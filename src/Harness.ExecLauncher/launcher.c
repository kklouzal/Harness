#define _GNU_SOURCE

#include <arpa/inet.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <linux/landlock.h>
#include <linux/openat2.h>
#include <poll.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/prctl.h>
#include <sys/resource.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <termios.h>
#include <time.h>
#include <unistd.h>

#ifndef LANDLOCK_ACCESS_FS_REFER
#define LANDLOCK_ACCESS_FS_REFER (1ULL << 13)
#endif
#ifndef LANDLOCK_ACCESS_FS_TRUNCATE
#define LANDLOCK_ACCESS_FS_TRUNCATE (1ULL << 14)
#endif
#ifndef LANDLOCK_ACCESS_FS_IOCTL_DEV
#define LANDLOCK_ACCESS_FS_IOCTL_DEV (1ULL << 15)
#endif
#ifndef LANDLOCK_SCOPE_SIGNAL
#define LANDLOCK_SCOPE_SIGNAL (1ULL << 1)
#endif
#ifndef LANDLOCK_ACCESS_NET_BIND_TCP
#define LANDLOCK_ACCESS_NET_BIND_TCP (1ULL << 0)
#endif
#ifndef LANDLOCK_ACCESS_NET_CONNECT_TCP
#define LANDLOCK_ACCESS_NET_CONNECT_TCP (1ULL << 1)
#endif
#ifndef SYS_openat2
#define SYS_openat2 437
#endif

#define INTERACTIVE_ARGUMENT "--interactive"
#define IDENTITY_ARGUMENT "--identity"
#define IDENTITY_TEXT_LENGTH 32
#define NO_NETWORK_ARGUMENT "--no-network"
#define PLAYWRIGHT_EXECUTABLE "/usr/local/bin/playwright-cli"
#define SETTLEMENT_PROOF_ARGUMENT "--settlement-proof"
#define POLICY_ARGUMENT "--policy"
#define GIT_ARGUMENT "--git"
#define EXEC_ARGUMENT "--exec"
#define MEDIA_ARGUMENT "--media-scratch"
#define GIT_EXECUTABLE "/usr/bin/git"
#define MAX_POLICY_ENTRIES 32
#define MAX_PATH_BYTES 4096
#define UUID_TEXT_LENGTH 36
#define CONTROL_INPUT 1
#define CONTROL_RESIZE 2
#define CONTROL_TERMINATE 3
#define CONTROL_HEADER_BYTES 5
#define MAX_CONTROL_INPUT_BYTES 16384
#define INTERACTIVE_CLEANUP_CONFIRMED "Harness interactive cleanup confirmed all owned descendants stopped."
#define INTERACTIVE_CLEANUP_UNCONFIRMED "Harness interactive cleanup could not confirm all owned descendants stopped."
#define SESSION_SHUTDOWN_ATTEMPTS 20
#define SESSION_SHUTDOWN_DELAY_NANOSECONDS 100000000L

struct harness_ruleset_attr {
    uint64_t handled_access_fs;
    uint64_t handled_access_net;
    uint64_t scoped;
};

struct harness_path_beneath_attr {
    uint64_t allowed_access;
    int32_t parent_fd;
    uint32_t reserved;
};

static volatile sig_atomic_t stop_requested = 0;
static volatile sig_atomic_t stop_signal = 0;
static pid_t cleanup_child = -1;
static int cleanup_master = -1;
static pid_t interactive_owner = -1;
static pid_t proof_owner = -1;
static int proof_fd = -1;

// Sandbox policy (project worktree and project-setup roots). The execution runtime builds
// it from a root descriptor; it arrives as a counted argv block parsed before
// the mode and workspace, so every entry is its own NUL-terminated argv string
// and can never be confused with the command or git arguments. No inherited
// descriptor is used (.NET cannot pass one without racing concurrent spawns),
// and stdin stays free for the PTY control protocol and git input. Every entry
// is revalidated here: canonical, symlink-free, an existing directory, and
// inside the workspace's own project. Agent roots carry no policy and keep the
// fixed workspace rule. Tests may repoint execution_root; production cannot.
enum policy_class { POLICY_READ_WRITE, POLICY_READ_ONLY, POLICY_READ_EXECUTE, POLICY_TEMPORARY };
struct policy_entry {
    const char *path;
    enum policy_class access_class;
    int descriptor;
};
static const char *execution_root = "/workspaces";
static int policy_requested = 0;
// --no-network: TCP bind/connect are denied by Landlock (ABI 4, Linux 6.7) for
// project checks. Older kernels cannot express it; the caller's offline
// configuration remains the only control there. UDP is never covered.
static int network_denied = 0;
// --media-scratch: compressing hostile media (companion specification 16.3). The workspace is one
// per-job directory, <root>/.harness-media/jobs/<uuid>, outside every agent root, and the only
// writable place the command can reach; network is denied, and address space and file size are
// bounded here because the execution container's CPU and memory are shared with agent commands. Tools are
// read-only, and there is no /tmp, /var, /proc or /sys.
static int media_mode = 0;
#define MEDIA_ROOT_DIRECTORY ".harness-media/jobs/"
#define MEDIA_ADDRESS_SPACE_BYTES (2ULL * 1024 * 1024 * 1024)
#define MEDIA_FILE_BYTES (512ULL * 1024 * 1024)
static size_t policy_count = 0;
static struct policy_entry policy_entries[MAX_POLICY_ENTRIES];
static char policy_project[MAX_PATH_BYTES];

static void terminate_session(pid_t session_id);
static int confirm_interactive_cleanup(pid_t session_id);
static int signal_session(pid_t session_id, int signal_number);
static int signal_children(pid_t parent_pid, int signal_number);
static int reap_owned_children(void);

static void write_process_proof(int confirmed)
{
    if (proof_fd < 0 || proof_owner != getpid()) return;
    unsigned char value = confirmed ? 1 : 0;
    ssize_t count;
    do { count = write(proof_fd, &value, 1); } while (count < 0 && errno == EINTR);
    (void)count; /* A missing/partial byte is unconfirmed, never a success default. */
    close(proof_fd);
    proof_fd = -1;
}

static void fail(const char *operation)
{
    int error = errno;
    pid_t owned_session = cleanup_child;
    if (cleanup_child > 0) {
        pid_t child = cleanup_child;
        int master = cleanup_master;
        cleanup_child = -1;
        cleanup_master = -1;
        if (master >= 0)
            close(master);
        terminate_session(child);
        int status;
        while (waitpid(child, &status, 0) < 0 && errno == EINTR) { }
        if (master >= 0)
            (void)confirm_interactive_cleanup(child);
    } else if (interactive_owner == getpid()) {
        // This supervisor failed before creating a child; child-side failures
        // inherit the owner PID and must never acknowledge supervisor cleanup.
        fprintf(stderr, INTERACTIVE_CLEANUP_CONFIRMED "\n");
    }
    fprintf(stderr, "Harness execution sandbox failed: %s (errno %d).\n", operation, error);
    int inspected = owned_session <= 0 ||
        (signal_session(owned_session, 0) == 0 && signal_children(getpid(), 0) == 0);
    write_process_proof(inspected && reap_owned_children());
    exit(125);
}

static int create_ruleset(const void *attribute, size_t size, uint32_t flags)
{
    return (int)syscall(SYS_landlock_create_ruleset, attribute, size, flags);
}

static void add_descriptor_rule(int ruleset, int parent, uint64_t access)
{
    struct harness_path_beneath_attr attribute = {
        .allowed_access = access,
        .parent_fd = parent,
        .reserved = 0
    };
    if (syscall(SYS_landlock_add_rule, ruleset, LANDLOCK_RULE_PATH_BENEATH, &attribute, 0) != 0) {
        close(parent);
        fail("could not add an allowed path");
    }
}

static void add_path_rule(int ruleset, const char *path, uint64_t access)
{
    int parent = open(path, O_PATH | O_CLOEXEC);
    if (parent < 0)
        fail("could not open an allowed path");
    add_descriptor_rule(ruleset, parent, access);
    close(parent);
}

static int is_canonical_uuid(const char *text, size_t length)
{
    if (length != UUID_TEXT_LENGTH)
        return 0;
    for (size_t index = 0; index < length; index++) {
        char value = text[index];
        if (index == 8 || index == 13 || index == 18 || index == 23) {
            if (value != '-')
                return 0;
        } else if (!((value >= '0' && value <= '9') || (value >= 'a' && value <= 'f'))) {
            return 0;
        }
    }
    return 1;
}

// Agent root: <root>/<uuid>. Policy roots: <root>/projects/<uuid> (project
// setup) or <root>/projects/<uuid>/worktrees/<uuid>; the project directory
// bounds every policy entry.
static int workspace_has_root_shape(const char *workspace, int with_policy, char project[MAX_PATH_BYTES])
{
    size_t root_length = strlen(execution_root);
    if (strncmp(workspace, execution_root, root_length) != 0 || workspace[root_length] != '/')
        return 0;
    const char *rest = workspace + root_length + 1;
    if (media_mode) {
        size_t media_length = strlen(MEDIA_ROOT_DIRECTORY);
        return strncmp(rest, MEDIA_ROOT_DIRECTORY, media_length) == 0
            && is_canonical_uuid(rest + media_length, strlen(rest + media_length));
    }
    if (!with_policy)
        return is_canonical_uuid(rest, strlen(rest));
    const char *projects = "projects/";
    if (strncmp(rest, projects, strlen(projects)) != 0)
        return 0;
    const char *project_id = rest + strlen(projects);
    const char *after_project = project_id + strnlen(project_id, UUID_TEXT_LENGTH);
    if (!is_canonical_uuid(project_id, (size_t)(after_project - project_id)))
        return 0;
    if (*after_project != '\0') {
        const char *worktrees = "/worktrees/";
        if (strncmp(after_project, worktrees, strlen(worktrees)) != 0)
            return 0;
        const char *conversation = after_project + strlen(worktrees);
        if (!is_canonical_uuid(conversation, strlen(conversation)))
            return 0;
    }
    size_t project_length = (size_t)(after_project - workspace);
    memcpy(project, workspace, project_length);
    project[project_length] = '\0';
    return 1;
}

static void enter_workspace(const char *requested_workspace, char workspace[MAX_PATH_BYTES])
{
    if (realpath(requested_workspace, workspace) == NULL)
        fail("workspace is unavailable");
    if (!workspace_has_root_shape(workspace, policy_requested, policy_project)) {
        errno = EPERM;
        fail("workspace is outside the execution root");
    }
    if (chdir(workspace) != 0)
        fail("could not enter workspace");
}

static int policy_path_is_lexically_canonical(const char *path)
{
    size_t length = strnlen(path, MAX_PATH_BYTES);
    if (length < 2 || length >= MAX_PATH_BYTES || path[0] != '/' || path[length - 1] == '/')
        return 0;
    const char *component = path + 1;
    while (1) {
        const char *end = strchr(component, '/');
        size_t component_length = end == NULL ? strlen(component) : (size_t)(end - component);
        if (component_length == 0
            || (component_length == 1 && component[0] == '.')
            || (component_length == 2 && component[0] == '.' && component[1] == '.'))
            return 0;
        if (end == NULL)
            return 1;
        component = end + 1;
    }
}

// Lexical policy parsing only; filesystem validation follows workspace entry.
static int parse_policy(int argc, char **argv, int index)
{
    if (index + 1 >= argc) {
        errno = EINVAL;
        fail("invalid invocation");
    }
    const char *count_text = argv[index + 1];
    size_t count_length = strlen(count_text);
    if (count_length == 0 || count_length > 2 || count_text[0] == '0') {
        errno = EINVAL;
        fail("invalid sandbox policy count");
    }
    size_t count = 0;
    for (size_t position = 0; position < count_length; position++) {
        if (count_text[position] < '0' || count_text[position] > '9') {
            errno = EINVAL;
            fail("invalid sandbox policy count");
        }
        count = count * 10 + (size_t)(count_text[position] - '0');
    }
    if (count < 1 || count > MAX_POLICY_ENTRIES) {
        errno = EINVAL;
        fail("invalid sandbox policy count");
    }
    index += 2;
    if ((size_t)(argc - index) < count * 2) {
        errno = EINVAL;
        fail("invalid invocation");
    }
    for (size_t entry = 0; entry < count; entry++) {
        const char *access_class = argv[index];
        const char *path = argv[index + 1];
        enum policy_class parsed;
        if (strcmp(access_class, "rw") == 0) parsed = POLICY_READ_WRITE;
        else if (strcmp(access_class, "ro") == 0) parsed = POLICY_READ_ONLY;
        else if (strcmp(access_class, "rx") == 0) parsed = POLICY_READ_EXECUTE;
        else if (strcmp(access_class, "tmp") == 0) parsed = POLICY_TEMPORARY;
        else {
            errno = EINVAL;
            fail("invalid sandbox policy class");
        }
        if (!policy_path_is_lexically_canonical(path)) {
            errno = EINVAL;
            fail("sandbox policy path is not canonical");
        }
        policy_entries[entry] = (struct policy_entry) {
            .path = path, .access_class = parsed, .descriptor = -1
        };
        index += 2;
    }
    policy_count = count;
    policy_requested = 1;
    return index;
}

// Runs after enter_workspace established the project bound. The descriptor
// opened here, with no symlink or magic-link resolution, is the one ruled.
static void open_policy_entries(void)
{
    size_t project_length = strlen(policy_project);
    for (size_t entry = 0; entry < policy_count; entry++) {
        const char *path = policy_entries[entry].path;
        char resolved[MAX_PATH_BYTES];
        if (realpath(path, resolved) == NULL)
            fail("sandbox policy path is unavailable");
        if (strcmp(resolved, path) != 0) {
            errno = EPERM;
            fail("sandbox policy path is not its canonical location");
        }
        if (strncmp(path, policy_project, project_length) != 0
            || (path[project_length] != '\0' && path[project_length] != '/')) {
            errno = EPERM;
            fail("sandbox policy path is outside the project");
        }
        for (size_t previous = 0; previous < entry; previous++) {
            if (strcmp(policy_entries[previous].path, path) == 0) {
                errno = EINVAL;
                fail("sandbox policy path is duplicated");
            }
        }
        struct open_how how = {
            .flags = O_PATH | O_DIRECTORY | O_CLOEXEC,
            .mode = 0,
            .resolve = RESOLVE_NO_SYMLINKS | RESOLVE_NO_MAGICLINKS
        };
        int descriptor = (int)syscall(SYS_openat2, AT_FDCWD, path, &how, sizeof(how));
        if (descriptor < 0)
            fail(errno == ENOTDIR ? "sandbox policy path is not a directory"
                : "could not open a sandbox policy path");
        policy_entries[entry].descriptor = descriptor;
    }
}

static int create_confinement_ruleset(uint64_t *handled_access)
{
    int abi = create_ruleset(NULL, 0, LANDLOCK_CREATE_RULESET_VERSION);
    if (abi < 1)
        fail("Landlock is unavailable");

    uint64_t handled = LANDLOCK_ACCESS_FS_EXECUTE |
        LANDLOCK_ACCESS_FS_WRITE_FILE | LANDLOCK_ACCESS_FS_READ_FILE |
        LANDLOCK_ACCESS_FS_READ_DIR | LANDLOCK_ACCESS_FS_REMOVE_DIR |
        LANDLOCK_ACCESS_FS_REMOVE_FILE | LANDLOCK_ACCESS_FS_MAKE_CHAR |
        LANDLOCK_ACCESS_FS_MAKE_DIR | LANDLOCK_ACCESS_FS_MAKE_REG |
        LANDLOCK_ACCESS_FS_MAKE_SOCK | LANDLOCK_ACCESS_FS_MAKE_FIFO |
        LANDLOCK_ACCESS_FS_MAKE_BLOCK | LANDLOCK_ACCESS_FS_MAKE_SYM;
    if (abi >= 2)
        handled |= LANDLOCK_ACCESS_FS_REFER;
    if (abi >= 3)
        handled |= LANDLOCK_ACCESS_FS_TRUNCATE;
    if (abi >= 5)
        handled |= LANDLOCK_ACCESS_FS_IOCTL_DEV;

    // No network rule is ever added, so every handled network right is denied.
    uint64_t handled_network = network_denied && abi >= 4
        ? LANDLOCK_ACCESS_NET_BIND_TCP | LANDLOCK_ACCESS_NET_CONNECT_TCP : 0;
    struct harness_ruleset_attr ruleset_attribute = {
        .handled_access_fs = handled,
        .handled_access_net = handled_network,
        .scoped = abi >= 6 ? LANDLOCK_SCOPE_SIGNAL : 0
    };
    // Each ABI accepts exactly the prefix it knows: fs (1), +net (4), +scoped (6).
    size_t attribute_size = abi >= 6 ? sizeof(ruleset_attribute)
        : abi >= 4 ? 2 * sizeof(uint64_t) : sizeof(uint64_t);
    int ruleset = create_ruleset(&ruleset_attribute, attribute_size, 0);
    if (ruleset < 0)
        fail("could not create Landlock ruleset");
    *handled_access = handled;
    return ruleset;
}

static uint64_t read_only_access(uint64_t handled)
{
    return (LANDLOCK_ACCESS_FS_READ_FILE | LANDLOCK_ACCESS_FS_READ_DIR) & handled;
}

static uint64_t read_execute_access(uint64_t handled)
{
    return (LANDLOCK_ACCESS_FS_READ_FILE | LANDLOCK_ACCESS_FS_READ_DIR |
        LANDLOCK_ACCESS_FS_EXECUTE) & handled;
}

static uint64_t temporary_access(uint64_t handled)
{
    return handled &
        ~(LANDLOCK_ACCESS_FS_EXECUTE | LANDLOCK_ACCESS_FS_MAKE_CHAR |
            LANDLOCK_ACCESS_FS_MAKE_BLOCK | LANDLOCK_ACCESS_FS_IOCTL_DEV);
}

// The fixed system list is identical for every root and is never carried in a
// policy, so a policy can neither widen nor narrow it.
static void add_system_rules(int ruleset, uint64_t handled)
{
    const char *executable_system[] = {
        "/usr", "/opt", "/bin", "/sbin", "/lib", "/lib64"
    };
    for (size_t index = 0; index < sizeof(executable_system) / sizeof(executable_system[0]); index++) {
        if (faccessat(AT_FDCWD, executable_system[index], F_OK, AT_EACCESS) == 0)
            add_path_rule(ruleset, executable_system[index], read_execute_access(handled));
    }
    const char *readable_system[] = { "/etc", "/var" };
    for (size_t index = 0; index < sizeof(readable_system) / sizeof(readable_system[0]); index++) {
        if (faccessat(AT_FDCWD, readable_system[index], F_OK, AT_EACCESS) == 0)
            add_path_rule(ruleset, readable_system[index], read_only_access(handled));
    }
    const char *kernel_metadata[] = { "/proc", "/sys" };
    for (size_t index = 0; index < sizeof(kernel_metadata) / sizeof(kernel_metadata[0]); index++) {
        if (faccessat(AT_FDCWD, kernel_metadata[index], F_OK, AT_EACCESS) == 0)
            add_path_rule(ruleset, kernel_metadata[index], read_only_access(handled));
    }
    const char *devices[] = {
        "/dev/null", "/dev/zero", "/dev/random", "/dev/urandom", "/dev/tty"
    };
    uint64_t device_access = (LANDLOCK_ACCESS_FS_READ_FILE |
        LANDLOCK_ACCESS_FS_WRITE_FILE | LANDLOCK_ACCESS_FS_IOCTL_DEV) & handled;
    for (size_t index = 0; index < sizeof(devices) / sizeof(devices[0]); index++) {
        if (faccessat(AT_FDCWD, devices[index], F_OK, AT_EACCESS) == 0)
            add_path_rule(ruleset, devices[index], device_access);
    }
    const char *writable_temporary[] = { "/tmp", "/dev/shm" };
    for (size_t index = 0; index < sizeof(writable_temporary) / sizeof(writable_temporary[0]); index++) {
        if (faccessat(AT_FDCWD, writable_temporary[index], F_OK, AT_EACCESS) == 0)
            add_path_rule(ruleset, writable_temporary[index], temporary_access(handled));
    }
}

static void enter_ruleset(int ruleset)
{
    if (prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) != 0)
        fail("could not set no-new-privileges");
    if (syscall(SYS_landlock_restrict_self, ruleset, 0) != 0)
        fail("could not enter Landlock ruleset");
    close(ruleset);
}

// Agent root: the workspace has every handled right, plus the system list.
static void apply_landlock(const char *workspace)
{
    uint64_t handled;
    int ruleset = create_confinement_ruleset(&handled);
    add_path_rule(ruleset, workspace, handled);
    add_system_rules(ruleset, handled);
    enter_ruleset(ruleset);
}

// Policy root: only the system list plus the validated, already opened entries;
// the workspace itself gets no implicit rule.
static void apply_policy_landlock(void)
{
    uint64_t handled;
    int ruleset = create_confinement_ruleset(&handled);
    add_system_rules(ruleset, handled);
    for (size_t entry = 0; entry < policy_count; entry++) {
        uint64_t access;
        switch (policy_entries[entry].access_class) {
        case POLICY_READ_WRITE: access = handled; break;
        case POLICY_READ_ONLY: access = read_only_access(handled); break;
        case POLICY_READ_EXECUTE: access = read_execute_access(handled); break;
        default: access = temporary_access(handled); break;
        }
        if (policy_entries[entry].descriptor < 0) {
            errno = EBADF;
            fail("sandbox policy path was not validated");
        }
        add_descriptor_rule(ruleset, policy_entries[entry].descriptor, access);
    }
    enter_ruleset(ruleset);
    for (size_t entry = 0; entry < policy_count; entry++) {
        close(policy_entries[entry].descriptor);
        policy_entries[entry].descriptor = -1;
    }
}

static const char *media_workspace = NULL;

static void apply_media_confinement(const char *workspace)
{
    uint64_t handled;
    network_denied = 1;
    int ruleset = create_confinement_ruleset(&handled);
    add_path_rule(ruleset, workspace, temporary_access(handled));
    const char *tools[] = { "/usr", "/bin", "/lib", "/lib64" };
    for (size_t index = 0; index < sizeof(tools) / sizeof(tools[0]); index++) {
        if (faccessat(AT_FDCWD, tools[index], F_OK, AT_EACCESS) == 0)
            add_path_rule(ruleset, tools[index], read_execute_access(handled));
    }
    if (faccessat(AT_FDCWD, "/etc/ld.so.cache", F_OK, AT_EACCESS) == 0)
        add_path_rule(ruleset, "/etc/ld.so.cache", LANDLOCK_ACCESS_FS_READ_FILE & handled);
    uint64_t device_access = (LANDLOCK_ACCESS_FS_READ_FILE | LANDLOCK_ACCESS_FS_WRITE_FILE) & handled;
    add_path_rule(ruleset, "/dev/null", device_access);
    add_path_rule(ruleset, "/dev/urandom", LANDLOCK_ACCESS_FS_READ_FILE & handled);
    enter_ruleset(ruleset);
    struct rlimit address_space = { MEDIA_ADDRESS_SPACE_BYTES, MEDIA_ADDRESS_SPACE_BYTES };
    struct rlimit file_size = { MEDIA_FILE_BYTES, MEDIA_FILE_BYTES };
    struct rlimit core = { 0, 0 };
    if (setrlimit(RLIMIT_AS, &address_space) != 0 || setrlimit(RLIMIT_FSIZE, &file_size) != 0
        || setrlimit(RLIMIT_CORE, &core) != 0)
        fail("could not set media job limits");
}

static void apply_confinement(const char *workspace)
{
    // The job alone enters the media domain (exec_program_child). Its supervisor reads /proc to
    // confirm cleanup and touches no media, and the job has no /proc at all.
    if (media_mode) {
        media_workspace = workspace;
        return;
    }
    if (policy_requested)
        apply_policy_landlock();
    else
        apply_landlock(workspace);
}

static void exec_command(const char *command_text)
{
    umask(002);
    char *const command[] = {
        "/bin/bash",
        "--noprofile",
        "--norc",
        "-c",
        (char *)command_text,
        NULL
    };
    execv("/bin/bash", command);
    fail("could not execute command shell");
}

// arguments[0] is replaced by the fixed git path; the rest are passed verbatim
// (no shell). stdin/stdout/stderr and the runtime-built environment are inherited.
static void exec_git(char **arguments)
{
    umask(002);
    arguments[0] = (char *)GIT_EXECUTABLE;
    execv(GIT_EXECUTABLE, arguments);
    fail("could not execute git");
}

static void exec_command_child(void *context)
{
    exec_command((const char *)context);
}

// --exec: an absolute program and its arguments, each its own argv string, without a
// shell. A long argument list (a project check's files) then needs only the total argv
// bound, not the 128 KiB bound of the single string a shell command would be.
static void exec_program(char **arguments)
{
    umask(002);
    execv(arguments[0], arguments);
    fail("could not execute program");
}

static void exec_program_child(void *context)
{
    if (media_mode)
        apply_media_confinement(media_workspace);
    exec_program((char **)context);
}

static void exec_git_child(void *context)
{
    exec_git((char **)context);
}

static int parse_dimension(const char *text)
{
    char *end = NULL;
    errno = 0;
    long value = strtol(text, &end, 10);
    if (errno != 0 || end == text || *end != '\0' || value < 1 || value > 500) {
        errno = EINVAL;
        fail("invalid terminal dimensions");
    }
    return (int)value;
}

static int open_pty(int rows, int columns, int *slave)
{
    int master = posix_openpt(O_RDWR | O_NOCTTY | O_CLOEXEC);
    if (master < 0 || grantpt(master) != 0 || unlockpt(master) != 0)
        fail("could not allocate pseudoterminal");

    char name[256];
    if (ptsname_r(master, name, sizeof(name)) != 0)
        fail("could not resolve pseudoterminal slave");
    *slave = open(name, O_RDWR | O_NOCTTY | O_CLOEXEC);
    if (*slave < 0)
        fail("could not open pseudoterminal slave");

    struct winsize size = {
        .ws_row = (unsigned short)rows,
        .ws_col = (unsigned short)columns,
        .ws_xpixel = 0,
        .ws_ypixel = 0
    };
    if (ioctl(master, TIOCSWINSZ, &size) != 0)
        fail("could not size pseudoterminal");
    return master;
}

static void configure_child_terminal(int master, int slave)
{
    close(master);
    if (setsid() < 0)
        fail("could not create interactive command session");
    if (ioctl(slave, TIOCSCTTY, 0) != 0)
        fail("could not attach controlling terminal");
    if (dup2(slave, STDIN_FILENO) < 0 ||
        dup2(slave, STDOUT_FILENO) < 0 ||
        dup2(slave, STDERR_FILENO) < 0)
        fail("could not attach interactive command streams");
    if (slave > STDERR_FILENO)
        close(slave);
}

// Inspection is tri-state: present/matching, gone/nonmatching, or unknown.
// An unreadable entry cannot establish that owned work has stopped.
static int process_info(pid_t pid, pid_t *parent_pid, char *state)
{
    char path[64];
    int length = snprintf(path, sizeof(path), "/proc/%ld/stat", (long)pid);
    if (length <= 0 || (size_t)length >= sizeof(path))
        return -1;
    FILE *file = fopen(path, "r");
    if (file == NULL)
        return errno == ENOENT || errno == ESRCH ? 0 : -1;
    char contents[4096];
    size_t count = fread(contents, 1, sizeof(contents) - 1, file);
    int failed = ferror(file);
    int read_error = errno;
    fclose(file);
    if (failed)
        return read_error == ENOENT || read_error == ESRCH ? 0 : -1;
    if (count == 0)
        return -1;
    contents[count] = '\0';
    char *name_end = strrchr(contents, ')');
    long parent = 0;
    if (name_end == NULL || sscanf(name_end + 1, " %c %ld", state, &parent) != 2
        || parent < 0)
        return -1;
    *parent_pid = (pid_t)parent;
    return 1;
}

static int belongs_to_session(pid_t pid, pid_t session_id)
{
    pid_t actual_session = getsid(pid);
    if (actual_session < 0)
        return errno == ESRCH ? 0 : -1;
    if (actual_session != session_id)
        return 0;
    pid_t parent_pid;
    char state;
    int result = process_info(pid, &parent_pid, &state);
    return result <= 0 ? result : state != 'Z';
}

static int is_live_child(pid_t pid, pid_t parent_pid)
{
    pid_t process_parent;
    char state;
    int result = process_info(pid, &process_parent, &state);
    return result <= 0 ? result : process_parent == parent_pid && state != 'Z';
}

static int signal_matching_processes(
    pid_t expected,
    int signal_number,
    int (*matches)(pid_t, pid_t),
    const char *description)
{
    DIR *directory = opendir("/proc");
    if (directory == NULL) {
        fprintf(stderr, "Harness execution cleanup could not inspect owned processes (errno %d).\n", errno);
        return -1;
    }
    int live = 0;
    int inspection_failed = 0;
    while (1) {
        errno = 0;
        struct dirent *entry = readdir(directory);
        if (entry == NULL) {
            inspection_failed |= errno != 0;
            break;
        }
        char *end = NULL;
        errno = 0;
        long value = strtol(entry->d_name, &end, 10);
        if (errno != 0 || end == entry->d_name || *end != '\0' || value <= 0)
            continue;
        pid_t pid = (pid_t)value;
        // Hold process identity before inspecting the numeric PID. A process
        // may exit/recycle between that inspection and delivery; signaling the
        // pinned handle then reports ESRCH instead of targeting its replacement.
        // pidfds predate this target's required openat2 kernel contract.
        int process = (int)syscall(SYS_pidfd_open, pid, 0);
        if (process < 0) {
            if (errno != ESRCH)
                inspection_failed = 1;
            continue;
        }
        int matched = matches(pid, expected);
        if (matched < 0)
            inspection_failed = 1;
        if (matched > 0) {
            if (syscall(SYS_pidfd_send_signal, process, signal_number, NULL, 0) == 0)
                live++;
            else if (errno != ESRCH) {
                inspection_failed = 1;
                fprintf(stderr,
                    "Harness execution cleanup could not signal %sprocess %ld.\n",
                    description, value);
            }
        }
        if (close(process) != 0)
            inspection_failed = 1;
    }
    closedir(directory);
    if (inspection_failed)
        fprintf(stderr, "Harness execution cleanup could not fully inspect owned processes.\n");
    return inspection_failed ? -1 : live;
}

static int signal_session(pid_t session_id, int signal_number)
{
    return signal_matching_processes(
        session_id, signal_number, belongs_to_session, "");
}

static int signal_children(pid_t parent_pid, int signal_number)
{
    return signal_matching_processes(
        parent_pid, signal_number, is_live_child, "child ");
}

// Admission must already be closed. ECHILD with __WALL includes children whose
// clone exit signal is not SIGCHLD; neither WNOHANG's zero nor a /proc census
// proves that a subreaper has no remaining child capable of creating work.
static int reap_owned_children_now(void)
{
    for (int reaped = 0; reaped < 4096; reaped++) {
        int status;
        pid_t child = waitpid(-1, &status, WNOHANG | __WALL);
        if (child > 0 || (child < 0 && errno == EINTR)) continue;
        if (child < 0) return errno == ECHILD ? 1 : -1;
        break;
    }
    return 0;
}

static int reap_owned_children(void)
{
    const struct timespec delay = { .tv_sec = 0, .tv_nsec = 10000000L };
    for (int attempt = 0; attempt < 20; attempt++) {
        int result = reap_owned_children_now();
        if (result != 0) return result > 0;
        nanosleep(&delay, NULL);
    }
    return 0;
}

static void terminate_session(pid_t session_id)
{
    if (signal_session(session_id, SIGTERM) < 0 || signal_children(getpid(), SIGTERM) < 0)
        return;
    const struct timespec delay = {
        .tv_sec = 0,
        .tv_nsec = SESSION_SHUTDOWN_DELAY_NANOSECONDS
    };
    for (int attempt = 0; attempt < SESSION_SHUTDOWN_ATTEMPTS; attempt++) {
        int session_live = signal_session(session_id, 0);
        int child_live = signal_children(getpid(), SIGTERM);
        if (session_live < 0 || child_live < 0)
            return;
        if (session_live == 0 && child_live == 0)
            return;
        nanosleep(&delay, NULL);
    }
    for (int attempt = 0; attempt < SESSION_SHUTDOWN_ATTEMPTS; attempt++) {
        if (signal_session(session_id, SIGKILL) < 0 || signal_children(getpid(), SIGKILL) < 0)
            return;
        nanosleep(&delay, NULL);
        if (signal_session(session_id, 0) == 0 && signal_children(getpid(), 0) == 0)
            return;
    }
}

// Child stderr is attached to the PTY; this marker is launcher-owned stderr.
static int confirm_interactive_cleanup(pid_t session_id)
{
    int session_live = signal_session(session_id, 0);
    int child_live = signal_children(getpid(), 0);
    int reaped = reap_owned_children();
    if (session_live >= 0 && child_live >= 0 && reaped) {
        fprintf(stderr, INTERACTIVE_CLEANUP_CONFIRMED "\n");
        return 1;
    }
    fprintf(stderr, INTERACTIVE_CLEANUP_UNCONFIRMED "\n");
    return 0;
}

static ssize_t read_exact(int descriptor, unsigned char *buffer, size_t length)
{
    size_t offset = 0;
    while (offset < length) {
        if (stop_requested) {
            errno = EINTR;
            return -1;
        }
        ssize_t count = read(descriptor, buffer + offset, length - offset);
        if (count == 0)
            return offset == 0 ? 0 : -1;
        if (count < 0) {
            if (errno == EINTR && !stop_requested)
                continue;
            return -1;
        }
        offset += (size_t)count;
    }
    return (ssize_t)offset;
}

static int write_all(int descriptor, const unsigned char *buffer, size_t length)
{
    size_t offset = 0;
    while (offset < length) {
        if (stop_requested) {
            errno = EINTR;
            return -1;
        }
        ssize_t count = write(descriptor, buffer + offset, length - offset);
        if (count < 0) {
            if (errno == EINTR && !stop_requested)
                continue;
            return -1;
        }
        if (count == 0) {
            errno = EIO;
            return -1;
        }
        offset += (size_t)count;
    }
    return 0;
}

static void request_stop(int signal_number)
{
    if (stop_signal == 0)
        stop_signal = signal_number;
    stop_requested = 1;
}

static void install_shutdown_handlers(void)
{
    struct sigaction action = { 0 };
    action.sa_handler = request_stop;
    sigemptyset(&action.sa_mask);
    if (sigaction(SIGTERM, &action, NULL) != 0 ||
        sigaction(SIGINT, &action, NULL) != 0 ||
        sigaction(SIGHUP, &action, NULL) != 0)
        fail("could not install interactive shutdown handlers");
}

static void restore_child_shutdown_signals(const sigset_t *previous_mask)
{
    struct sigaction action = { 0 };
    action.sa_handler = SIG_DFL;
    sigemptyset(&action.sa_mask);
    if (sigaction(SIGTERM, &action, NULL) != 0 ||
        sigaction(SIGINT, &action, NULL) != 0 ||
        sigaction(SIGHUP, &action, NULL) != 0 ||
        sigprocmask(SIG_SETMASK, previous_mask, NULL) != 0)
        fail("could not restore child signal handling");
}

static int command_exit_code(int status)
{
    if (WIFEXITED(status))
        return WEXITSTATUS(status);
    if (WIFSIGNALED(status)) {
        int value = 128 + WTERMSIG(status);
        return value > 255 ? 255 : value;
    }
    return 125;
}

// Ordinary commands own their descendants until the command exits. Keeping the
// supervisor outside the command session also lets it clean up after cancellation.
// Playwright intentionally has a separate, longer-lived daemon contract.
static void protect_supervisor(void)
{
    // Same-UID commands must not reopen owner descriptors through /proc or
    // ptrace cleanup authority. This also protects the interactive diagnostic
    // pipe, not only tracked file proofs. exec restores child dumpability.
    if (prctl(PR_SET_DUMPABLE, 0, 0, 0, 0) != 0)
        fail("could not protect execution supervisor");
}

static int run_supervised(void (*exec_child)(void *), void *context)
{
    protect_supervisor();
    if (prctl(PR_SET_CHILD_SUBREAPER, 1, 0, 0, 0) != 0)
        fail("could not configure command descendant cleanup");
    install_shutdown_handlers();
    sigset_t shutdown_mask;
    sigset_t previous_mask;
    sigemptyset(&shutdown_mask);
    sigaddset(&shutdown_mask, SIGTERM);
    sigaddset(&shutdown_mask, SIGINT);
    sigaddset(&shutdown_mask, SIGHUP);
    sigaddset(&shutdown_mask, SIGCHLD);
    if (sigprocmask(SIG_BLOCK, &shutdown_mask, &previous_mask) != 0)
        fail("could not block command shutdown signals");
    if (stop_requested) {
        if (sigprocmask(SIG_SETMASK, &previous_mask, NULL) != 0)
            fail("could not restore command shutdown signals");
        write_process_proof(1); /* No child was created. */
        return stop_signal > 0 ? 128 + stop_signal : 125;
    }

    pid_t child = fork();
    if (child < 0)
        fail("could not fork command");
    if (child == 0) {
        if (proof_fd >= 0) { close(proof_fd); proof_fd = -1; }
        restore_child_shutdown_signals(&previous_mask);
        if (setsid() < 0)
            fail("could not create child command session");
        exec_child(context);
    }
    cleanup_child = child;

    int status = 0;
    int child_exited = 0;
    while (!stop_requested) {
        // Keep child/shutdown signals blocked from the nonblocking reap through
        // the atomic signal wait: a shutdown arriving between them stays pending.
        // Reap adopted children while the command is still running as well.
        siginfo_t observed = { 0 };
        int inspected = waitid(P_ALL, 0, &observed, WEXITED | WNOHANG | WNOWAIT | __WALL);
        if (inspected == 0 && observed.si_pid == child) {
            child_exited = 1;
            break;
        }
        if (inspected < 0 && errno != EINTR)
            fail("could not wait for command");
        if (inspected < 0) continue;
        if (observed.si_pid > 0) {
            int adopted;
            if (waitpid(observed.si_pid, &adopted, WNOHANG | __WALL) < 0 && errno != EINTR)
                fail("could not reap adopted command child");
            continue;
        }
        int received = sigwaitinfo(&shutdown_mask, NULL);
        if (received == SIGTERM || received == SIGINT || received == SIGHUP)
            request_stop(received);
        else if (received < 0 && errno != EINTR)
            fail("could not wait for command signal");
    }
    if (sigprocmask(SIG_SETMASK, &previous_mask, NULL) != 0)
        fail("could not restore command shutdown signals");

    int leftovers = child_exited &&
        (signal_session(child, 0) != 0 || signal_children(getpid(), 0) != 0);
    terminate_session(child);
    // Keep the root zombie's PID reserved through signaling, then retrieve its
    // exact status before a generic reap can consume it.
    int session_inspection = signal_session(child, 0);
    int child_inspection = signal_children(getpid(), 0);
    while (waitpid(child, &status, 0) < 0) {
        if (errno != EINTR)
            fail("could not reap command");
    }
    int reaped = reap_owned_children();
    cleanup_child = -1;
    int unresolved = !reaped || session_inspection < 0 || child_inspection < 0;
    write_process_proof(!unresolved);
    if (unresolved)
        fprintf(stderr, "Harness command cleanup could not confirm all owned descendants stopped.\n");
    else if (leftovers)
        fprintf(stderr, "Harness stopped descendants left running after the command exited; use a tracked background job with a foreground command for persistent work.\n");
    if (stop_signal > 0)
        return 128 + stop_signal;
    int result = command_exit_code(status);
    return result == 0 && (leftovers || unresolved) ? 125 : result;
}

static int run_supervised_command(const char *command_text)
{
    return run_supervised(exec_command_child, (void *)command_text);
}

static int run_supervised_git(char **arguments)
{
    return run_supervised(exec_git_child, arguments);
}

static int run_supervised_program(char **arguments)
{
    return run_supervised(exec_program_child, arguments);
}

static int relay_interactive(pid_t child, int master)
{
    signal(SIGPIPE, SIG_IGN);

    int flags = fcntl(master, F_GETFL, 0);
    if (flags < 0 || fcntl(master, F_SETFL, flags | O_NONBLOCK) != 0)
        fail("could not configure pseudoterminal master");

    unsigned char pending_input[MAX_CONTROL_INPUT_BYTES];
    size_t pending_length = 0;
    size_t pending_offset = 0;
    int child_status = 0;
    int child_exited = 0;
    int master_closed = 0;
    int cleanup_started = 0;

    while (!master_closed || !child_exited) {
        // Reap adopted children while the terminal runs: their zombies would otherwise
        // hold process slots for its whole life. The command itself stays unreaped
        // until its session is cleaned up.
        for (int reaped = 0; !child_exited && reaped < 256; reaped++) {
            siginfo_t observed = { 0 };
            if (waitid(P_ALL, 0, &observed, WEXITED | WNOHANG | WNOWAIT | __WALL) != 0) {
                if (errno == EINTR)
                    continue;
                fail("could not inspect interactive command");
            }
            if (observed.si_pid == 0)
                break;
            int adopted;
            if (observed.si_pid == child)
                child_exited = 1;
            else if (waitpid(observed.si_pid, &adopted, WNOHANG | __WALL) < 0 && errno != EINTR)
                fail("could not reap adopted interactive child");
        }

        if ((stop_requested || child_exited) && !cleanup_started) {
            cleanup_started = 1;
            terminate_session(child);
        }

        struct pollfd descriptors[2] = {
            {
                .fd = master,
                .events = (short)(POLLIN | (pending_offset < pending_length ? POLLOUT : 0)),
                .revents = 0
            },
            {
                .fd = STDIN_FILENO,
                .events = pending_offset < pending_length || stop_requested ? 0 : POLLIN,
                .revents = 0
            }
        };
        int polled = poll(descriptors, 2, 100);
        if (polled < 0) {
            if (errno == EINTR)
                continue;
            fail("interactive relay polling failed");
        }

        if (descriptors[0].revents & (POLLIN | POLLHUP | POLLERR)) {
            unsigned char output[8192];
            while (1) {
                ssize_t count = read(master, output, sizeof(output));
                if (count > 0) {
                    if (write_all(STDOUT_FILENO, output, (size_t)count) != 0) {
                        stop_requested = 1;
                        break;
                    }
                    continue;
                }
                if (count == 0 || (count < 0 && errno == EIO))
                    master_closed = 1;
                else if (count < 0 && errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR)
                    fail("could not read pseudoterminal output");
                break;
            }
        }

        if (descriptors[0].revents & POLLOUT) {
            ssize_t count = write(master, pending_input + pending_offset,
                pending_length - pending_offset);
            if (count > 0) {
                pending_offset += (size_t)count;
                if (pending_offset == pending_length) {
                    pending_offset = 0;
                    pending_length = 0;
                }
            } else if (count == 0) {
                fail("pseudoterminal input write made no progress");
            } else if (count < 0 && errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR) {
                fail("could not write pseudoterminal input");
            }
        }

        if (descriptors[1].revents & (POLLIN | POLLHUP)) {
            unsigned char header[CONTROL_HEADER_BYTES];
            ssize_t header_count = read_exact(STDIN_FILENO, header, sizeof(header));
            if (header_count == 0) {
                stop_requested = 1;
                continue;
            }
            if (header_count != (ssize_t)sizeof(header)) {
                if (stop_requested)
                    continue;
                fail("interactive control header was incomplete");
            }
            if (stop_requested)
                continue;
            uint32_t network_length;
            memcpy(&network_length, header + 1, sizeof(network_length));
            uint32_t length = ntohl(network_length);

            if (header[0] == CONTROL_INPUT) {
                if (length == 0 || length > MAX_CONTROL_INPUT_BYTES)
                    fail("interactive input frame was invalid");
                ssize_t input_count = read_exact(STDIN_FILENO, pending_input, length);
                if (input_count != (ssize_t)length) {
                    if (stop_requested)
                        continue;
                    fail("interactive input frame was incomplete");
                }
                if (stop_requested)
                    continue;
                pending_length = length;
                pending_offset = 0;
            } else if (header[0] == CONTROL_RESIZE) {
                unsigned char dimensions[4];
                if (length != sizeof(dimensions))
                    fail("interactive resize frame was invalid");
                ssize_t dimension_count = read_exact(
                    STDIN_FILENO, dimensions, sizeof(dimensions));
                if (dimension_count != (ssize_t)sizeof(dimensions)) {
                    if (stop_requested)
                        continue;
                    fail("interactive resize frame was invalid");
                }
                if (stop_requested)
                    continue;
                uint16_t network_rows;
                uint16_t network_columns;
                memcpy(&network_rows, dimensions, sizeof(network_rows));
                memcpy(&network_columns, dimensions + 2, sizeof(network_columns));
                struct winsize size = {
                    .ws_row = ntohs(network_rows),
                    .ws_col = ntohs(network_columns),
                    .ws_xpixel = 0,
                    .ws_ypixel = 0
                };
                if (size.ws_row == 0 || size.ws_col == 0 ||
                    ioctl(master, TIOCSWINSZ, &size) != 0)
                    fail("could not resize pseudoterminal");
            } else if (header[0] == CONTROL_TERMINATE) {
                if (length != 0)
                    fail("interactive terminate frame was invalid");
                stop_requested = 1;
            } else {
                fail("interactive control operation was unknown");
            }
        }
    }

    close(master);
    cleanup_master = -1;
    while (waitpid(child, &child_status, 0) < 0) {
        if (errno != EINTR)
            fail("could not reap interactive command");
    }
    int settled = confirm_interactive_cleanup(child);
    cleanup_child = -1;
    if (!settled)
        return 125;
    if (stop_signal > 0)
        return 128 + stop_signal;
    return command_exit_code(child_status);
}

static int run_interactive(const char *workspace, const char *rows_text,
    const char *columns_text, const char *command_text)
{
    interactive_owner = getpid();
    protect_supervisor();
    int rows = parse_dimension(rows_text);
    int columns = parse_dimension(columns_text);
    int slave = -1;
    int master = open_pty(rows, columns, &slave);

    apply_confinement(workspace);
    if (prctl(PR_SET_CHILD_SUBREAPER, 1, 0, 0, 0) != 0)
        fail("could not configure interactive descendant cleanup");
    install_shutdown_handlers();

    sigset_t shutdown_mask;
    sigset_t previous_mask;
    sigset_t execution_mask;
    sigemptyset(&shutdown_mask);
    sigaddset(&shutdown_mask, SIGTERM);
    sigaddset(&shutdown_mask, SIGINT);
    sigaddset(&shutdown_mask, SIGHUP);
    if (sigprocmask(SIG_BLOCK, &shutdown_mask, &previous_mask) != 0)
        fail("could not block interactive shutdown signals");
    execution_mask = previous_mask;
    sigdelset(&execution_mask, SIGTERM);
    sigdelset(&execution_mask, SIGINT);
    sigdelset(&execution_mask, SIGHUP);
    if (stop_requested) {
        close(master);
        close(slave);
        if (sigprocmask(SIG_SETMASK, &execution_mask, NULL) != 0)
            fail("could not restore interactive shutdown signals");
        fprintf(stderr, INTERACTIVE_CLEANUP_CONFIRMED "\n");
        return stop_signal > 0 ? 128 + stop_signal : 125;
    }

    int start_gate[2];
    if (socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, start_gate) != 0)
        fail("could not create interactive start gate");
    pid_t child = fork();
    if (child < 0)
        fail("could not fork interactive command");
    if (child == 0) {
        close(start_gate[0]);
        restore_child_shutdown_signals(&execution_mask);
        unsigned char start = 0;
        ssize_t received;
        do {
            received = read(start_gate[1], &start, sizeof(start));
        } while (received < 0 && errno == EINTR);
        close(start_gate[1]);
        if (received != (ssize_t)sizeof(start) || start != 1) {
            close(master);
            close(slave);
            _exit(125);
        }
        configure_child_terminal(master, slave);
        exec_command(command_text);
    }

    close(start_gate[1]);
    close(slave);
    cleanup_child = child;
    cleanup_master = master;
    if (sigprocmask(SIG_SETMASK, &execution_mask, NULL) != 0)
        fail("could not restore interactive shutdown signals");
    if (!stop_requested) {
        unsigned char start = 1;
        ssize_t sent;
        do {
            sent = send(start_gate[0], &start, sizeof(start), MSG_NOSIGNAL);
        } while (sent < 0 && errno == EINTR && !stop_requested);
        if (sent != (ssize_t)sizeof(start) && !stop_requested) {
            int gate_error = errno;
            close(start_gate[0]);
            if (gate_error == EPIPE || gate_error == ECONNRESET)
                return relay_interactive(child, master);
            errno = gate_error;
            fail("could not release interactive command");
        }
    }
    close(start_gate[0]);
    return relay_interactive(child, master);
}

#include "playwright-owner.h"

static void open_process_proof(const char *path)
{
    const char *prefix = "/run/harness-exec/process-proofs/";
    if (strncmp(path, prefix, strlen(prefix)) != 0 || strlen(path + strlen(prefix)) != 32) {
        errno = EINVAL; fail("invalid process proof path");
    }
    for (const char *p = path + strlen(prefix); *p; p++)
        if (!((*p >= '0' && *p <= '9') || (*p >= 'a' && *p <= 'f'))) {
            errno = EINVAL; fail("invalid process proof identity");
        }
    proof_fd = open(path, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0600);
    if (proof_fd < 0) fail("could not create protected process proof");
    proof_owner = getpid();
}

static void invalid_invocation(void)
{
    errno = EINVAL;
    fail("invalid invocation");
}

// A per-launch identity token: 32 lowercase hexadecimal characters.
static int is_identity_token(const char *text)
{
    if (strlen(text) != IDENTITY_TEXT_LENGTH)
        return 0;
    for (const char *p = text; *p; p++)
        if (!((*p >= '0' && *p <= '9') || (*p >= 'a' && *p <= 'f')))
            return 0;
    return 1;
}

// Grammar (strictly left to right; anything else fails closed). PREFIX is
// [--identity ID] [--settlement-proof PROOF] [--no-network]; the identity is
// never interpreted: it makes this launch's command line unique, so the runtime
// can prove which process a pinned process handle names before signaling it.
//   PREFIX [--policy COUNT {CLASS PATH}xCOUNT] WORKSPACE COMMAND
//   [--identity ID] [--no-network] [--policy COUNT {CLASS PATH}xCOUNT] --interactive WORKSPACE ROWS COLUMNS COMMAND
//   PREFIX --policy COUNT {CLASS PATH}xCOUNT --git WORKSPACE GITARG...
//   PREFIX [--policy COUNT {CLASS PATH}xCOUNT] --exec WORKSPACE /ABSOLUTE/PROGRAM ARG...
//   PREFIX --media-scratch --exec WORKSPACE /ABSOLUTE/PROGRAM ARG...
//   <browser owner mode> PROOF WORKSPACE -s=...  (agent root, no policy)
int main(int argc, char **argv)
{
    int browser_owner = argc == 5 && strcmp(argv[1], HPO_MANAGED_MODE) == 0;
    int browser_maintenance = argc == 5 && strcmp(argv[1], HPO_MAINTENANCE_MODE) == 0;
    char workspace[MAX_PATH_BYTES];
    if (browser_owner || browser_maintenance) {
        open_process_proof(argv[2]);
        enter_workspace(argv[3], workspace);
        if ((browser_owner && (strncmp(argv[4], "-s=conversation-", 16) != 0 || strlen(argv[4]) > 128))
            || (browser_maintenance && (strncmp(argv[4], "-s=", 3) != 0 || strlen(argv[4]) < 4
                || strlen(argv[4]) > 250 || strchr(argv[4] + 3, '/') != NULL))) {
            errno = EINVAL; fail("invalid owned browser session identity");
        }
        return run_playwright_owner(workspace, argv[4], browser_maintenance);
    }
    if (argc > 1 && (strcmp(argv[1], HPO_MANAGED_MODE) == 0 || strcmp(argv[1], HPO_MAINTENANCE_MODE) == 0))
        invalid_invocation();

    int index = 1;
    if (index < argc && strcmp(argv[index], IDENTITY_ARGUMENT) == 0) {
        if (index + 1 >= argc || !is_identity_token(argv[index + 1])) {
            errno = EINVAL;
            fail("invalid launch identity");
        }
        index += 2;
    }
    int proof_mode = 0;
    if (index < argc && strcmp(argv[index], SETTLEMENT_PROOF_ARGUMENT) == 0) {
        if (index + 1 >= argc)
            invalid_invocation();
        open_process_proof(argv[index + 1]);
        proof_mode = 1;
        index += 2;
    }
    if (index < argc && strcmp(argv[index], NO_NETWORK_ARGUMENT) == 0) {
        network_denied = 1;
        index++;
    }
    if (index < argc && strcmp(argv[index], MEDIA_ARGUMENT) == 0) {
        media_mode = 1;
        index++;
    }
    if (!media_mode && index < argc && strcmp(argv[index], POLICY_ARGUMENT) == 0)
        index = parse_policy(argc, argv, index);
    int remaining = argc - index;
    int interactive = remaining >= 1 && strcmp(argv[index], INTERACTIVE_ARGUMENT) == 0;
    int git = remaining >= 1 && strcmp(argv[index], GIT_ARGUMENT) == 0;
    int program = remaining >= 1 && strcmp(argv[index], EXEC_ARGUMENT) == 0;
    if (interactive) {
        if (proof_mode || media_mode || remaining != 5)
            invalid_invocation();
        interactive_owner = getpid();
    } else if (git) {
        if (!policy_requested || media_mode || remaining < 3)
            invalid_invocation();
    } else if (program) {
        if (remaining < 3 || argv[index + 2][0] != '/')
            invalid_invocation();
    } else if (media_mode) {
        invalid_invocation();
    } else if (remaining != 2 || strncmp(argv[index], "--", 2) == 0) {
        invalid_invocation();
    }

    enter_workspace(interactive || git || program ? argv[index + 1] : argv[index], workspace);
    if (policy_requested)
        open_policy_entries();
    if (interactive)
        return run_interactive(workspace, argv[index + 2], argv[index + 3], argv[index + 4]);

    apply_confinement(workspace);
    if (setsid() < 0)
        fail("could not create command process group");
    if (git)
        return run_supervised_git(&argv[index + 1]);
    if (program)
        return run_supervised_program(&argv[index + 2]);
    return run_supervised_command(argv[index + 1]);
}
