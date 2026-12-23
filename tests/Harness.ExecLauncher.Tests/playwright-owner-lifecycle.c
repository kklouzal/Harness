#define _GNU_SOURCE
#include <dirent.h>
#include <sys/types.h>
#include <unistd.h>
#include <sched.h>
static int fixture_execv(const char *path, char *const arguments[]);
static DIR *fixture_opendir(const char *path);
#define execv fixture_execv
#define opendir fixture_opendir
#define main launcher_main
#include "../../src/Harness.ExecLauncher/launcher.c"
#undef main
#undef opendir
#undef execv

static volatile sig_atomic_t fail_next_process_scan;

static void fail_next_scan(int signal_number) { (void)signal_number; fail_next_process_scan = 1; }

static DIR *fixture_opendir(const char *path)
{
    if (fail_next_process_scan && strcmp(path, "/proc") == 0) {
        fail_next_process_scan = 0;
        errno = EIO;
        return NULL;
    }
    return opendir(path);
}

static int block_parent(void *unused)
{
    (void)unused;
    FILE *file = fopen("browser-owner-blocker.pid", "w");
    if (file == NULL || fprintf(file, "%ld", (long)getpid()) < 0 || fclose(file) != 0) _exit(1);
    for (;;) pause();
}

// A detached process in uninterruptible sleep: CLONE_VFORK holds it until its
// child ends. A process waiting for a slow disk behaves the same.
static void leave_blocked_process(void)
{
    static char stack[64 * 1024];
    pid_t process = fork();
    if (process == 0) {
        int null = open("/dev/null", O_RDWR);
        if (setsid() < 0 || dup2(null, STDOUT_FILENO) < 0 || dup2(null, STDERR_FILENO) < 0
            || clone(block_parent, stack + sizeof(stack), CLONE_VFORK | SIGCHLD, NULL) < 0) _exit(1);
        for (;;) pause();
    }
    _exit(process < 0 ? 1 : HPO_COMPLETION_SUCCESS);
}

static int fixture_execv(const char *path, char *const arguments[])
{
    if (strcmp(path, PLAYWRIGHT_EXECUTABLE) != 0) return execv(path, arguments);
    const char *operation = arguments[3];
    if (strcmp(operation, "block") == 0) leave_blocked_process();
    const char *script = strcmp(operation, "spawn") == 0
        ? "import os,time; p=os.fork(); "
          "exec('if p == 0:\\n os.setsid(); n=os.open(\"/dev/null\",os.O_RDWR); [os.dup2(n,f) for f in (0,1,2)]; c=os.fork();\\n if c == 0: os.setsid(); time.sleep(120); os._exit(0)\\n open(\"browser-owner-daemon.pid\",\"w\").write(str(os.getpid())); open(\"browser-owner-child.pid\",\"w\").write(str(c)); time.sleep(120); os._exit(0)'); "
          "print('{\"ready\":true}',flush=True)"
        : strcmp(operation, "overflow") == 0
            ? "import sys; sys.stdout.write('x'*40000); sys.stderr.write('y'*5000)"
            : "print('{\"reply\":true}',flush=True)";
    char completed[4096];
    if (snprintf(completed, sizeof(completed), "%s%s", script,
            strcmp(operation, "unexpected") == 0 ? "" : "; raise SystemExit(200)") >= (int)sizeof(completed)) return -1;
    char *const python[] = { "/usr/bin/python3", "-u", "-c", completed, NULL };
    return execv(python[0], python);
}

static int send_command(int descriptor, uint64_t id, const char *operation)
{
    const char *arguments[] = { "--json", "-s=fixture", operation };
    unsigned char frame[512];
    frame[0] = HPO_EXEC;
    hpo_put64(frame + 5, id);
    hpo_put32(frame + 13, 3);
    size_t offset = 17;
    for (size_t index = 0; index < 3; index++) {
        size_t length = strlen(arguments[index]);
        hpo_put32(frame + offset, (uint32_t)length);
        offset += 4;
        memcpy(frame + offset, arguments[index], length);
        offset += length;
    }
    hpo_put32(frame + 1, (uint32_t)(offset - 5));
    return write_all(descriptor, frame, offset);
}

static int read_reply(int descriptor, uint64_t id, int overflow, int receipt)
{
    unsigned char header[5];
    if (read_exact(descriptor, header, sizeof(header)) != (ssize_t)sizeof(header)
        || header[0] != HPO_COMPLETED) return 1;
    uint32_t length = hpo_u32(header + 1);
    unsigned char result[HPO_REPLY_FIXED_BYTES + HPO_MAX_STDOUT + HPO_MAX_STDERR];
    if (length < HPO_REPLY_FIXED_BYTES || length > sizeof(result)
        || read_exact(descriptor, result, length) != (ssize_t)length) return 1;
    return hpo_u64(result) != id || hpo_u32(result + 8) != 0
        || hpo_u32(result + 12) != (uint32_t)overflow || hpo_u32(result + 16) != (uint32_t)overflow
        || hpo_u32(result + 24) != (uint32_t)receipt
        || (overflow && (hpo_u32(result + 20) != HPO_MAX_STDOUT || length != sizeof(result)));
}

static int inspect_owner(int input, int output, uint64_t id, pid_t process, uint64_t started, unsigned char expected)
{
    unsigned char frame[25];
    frame[0] = HPO_INSPECT;
    hpo_put32(frame + 1, 20);
    hpo_put64(frame + 5, id);
    hpo_put32(frame + 13, (uint32_t)process);
    hpo_put64(frame + 17, started);
    if (write_all(input, frame, sizeof(frame)) != 0) return 1;
    unsigned char reply[14];
    return read_exact(output, reply, sizeof(reply)) != (ssize_t)sizeof(reply)
        || reply[0] != HPO_AUTHORITY || hpo_u32(reply + 1) != 9
        || hpo_u64(reply + 5) != id || reply[13] != expected;
}

static int set_paused(int input, int output, unsigned char kind, unsigned char expected)
{
    unsigned char frame[5] = { kind, 0, 0, 0, 0 };
    if (write_all(input, frame, sizeof(frame)) != 0) return 1;
    unsigned char reply[6];
    return read_exact(output, reply, sizeof(reply)) != (ssize_t)sizeof(reply)
        || reply[0] != HPO_PAUSED || hpo_u32(reply + 1) != 1 || reply[5] != expected;
}

static int is_stopped(pid_t process)
{
    pid_t parent;
    char state = '?';
    return process_info(process, &parent, &state) == 1 && state == 'T';
}

static pid_t read_marker(const char *workspace, const char *name)
{
    char path[4096];
    if (snprintf(path, sizeof(path), "%s/%s", workspace, name) >= (int)sizeof(path)) return -1;
    for (int attempt = 0; attempt < 200; attempt++) {
        FILE *file = fopen(path, "r");
        if (file != NULL) {
            long value = 0;
            int parsed = fscanf(file, "%ld", &value);
            fclose(file);
            if (parsed == 1 && value > 0) return (pid_t)value;
        }
        usleep(10000);
    }
    return -1;
}

// The blocked process keeps the tree from stopping in time. Its own stop was
// already sent then, and must not take effect once it wakes.
static int check_blocked_process(int input, int output, const char *workspace, uint64_t id)
{
    if (send_command(input, id, "block") != 0 || read_reply(output, id, 0, 1)) return 1;
    pid_t blocker = read_marker(workspace, "browser-owner-blocker.pid"), blocked, parent;
    char path[4096], state = '?';
    if (snprintf(path, sizeof(path), "%s/browser-owner-blocker.pid", workspace) >= (int)sizeof(path)
        || unlink(path) != 0 || blocker <= 0 || process_info(blocker, &blocked, &state) != 1) return 1;
    int failed = process_info(blocked, &parent, &state) != 1 || state != 'D';
    failed |= set_paused(input, output, HPO_PAUSE, 0) || is_stopped(blocker);
    failed |= kill(blocker, SIGKILL) != 0;
    do usleep(10000); while (process_info(blocked, &parent, &state) == 1 && state != 'S' && state != 'T');
    return failed || state != 'S';
}

static int check_owner(const char *directory, const char *workspace, int close_paused)
{
    char proof_path[4096];
    if (snprintf(proof_path, sizeof(proof_path), "%s/browser-proof", directory) >= (int)sizeof(proof_path)) return 1;
    int proof = open(proof_path, O_RDWR | O_CREAT | O_EXCL | O_CLOEXEC, 0600);
    int input[2], output[2];
    if (proof < 0 || pipe2(input, O_CLOEXEC) != 0 || pipe2(output, O_CLOEXEC) != 0) return 1;
    pid_t owner = fork();
    if (owner < 0) return 1;
    if (owner == 0) {
        close(input[1]); close(output[0]);
        if (dup2(input[0], STDIN_FILENO) < 0 || dup2(output[1], STDOUT_FILENO) < 0) _exit(90);
        close(input[0]); close(output[1]);
        proof_fd = proof;
        proof_owner = getpid();
        if (chdir(workspace) != 0) _exit(90);
        signal(SIGUSR1, fail_next_scan);
        int result = run_playwright_owner(workspace, "-s=fixture", 0);
        _exit(fail_next_process_scan ? 91 : result);
    }
    close(input[0]); close(output[1]);
    int failed = 0;
    unsigned char hello[4];
    failed |= read_exact(output[0], hello, sizeof(hello)) != (ssize_t)sizeof(hello)
        || memcmp(hello, "HPB2", sizeof(hello)) != 0;
    failed |= send_command(input[1], 1, "spawn") != 0 || read_reply(output[0], 1, 0, 1);
    pid_t daemon = read_marker(workspace, "browser-owner-daemon.pid");
    pid_t descendant = read_marker(workspace, "browser-owner-child.pid");
    struct stat before;
    failed |= daemon <= 0 || descendant <= 0 || fstat(proof, &before) != 0 || before.st_size != 0;
    if (daemon > 0) failed |= kill(daemon, 0) != 0;
    if (descendant > 0) failed |= kill(descendant, 0) != 0;
    pid_t parent;
    uint64_t daemon_start = 0, caller_start = 0;
    failed |= hpo_identity(daemon, &parent, &daemon_start) != 0;
    failed |= hpo_identity(getpid(), &parent, &caller_start) != 0;
    failed |= inspect_owner(input[1], output[0], 2, daemon, daemon_start, HPO_OWNED);
    failed |= inspect_owner(input[1], output[0], 3, daemon, daemon_start + 1, HPO_FOREIGN);
    failed |= inspect_owner(input[1], output[0], 4, getpid(), caller_start, HPO_FOREIGN);
    failed |= send_command(input[1], 5, "reply") != 0 || read_reply(output[0], 5, 0, 1);
    // A pause stops the detached daemon and its child in a session of its own.
    failed |= set_paused(input[1], output[0], HPO_PAUSE, 1) || !is_stopped(daemon) || !is_stopped(descendant);
    failed |= set_paused(input[1], output[0], HPO_RESUME, 0) || is_stopped(daemon) || is_stopped(descendant);
    // A tree that cannot be stopped as a whole keeps running.
    failed |= kill(owner, SIGUSR1) != 0 || set_paused(input[1], output[0], HPO_PAUSE, 0)
        || is_stopped(daemon) || is_stopped(descendant);
    // An action never meets a stopped browser: it continues the tree first.
    failed |= set_paused(input[1], output[0], HPO_PAUSE, 1);
    failed |= inspect_owner(input[1], output[0], 6, daemon, daemon_start, HPO_OWNED) || !is_stopped(daemon);
    failed |= send_command(input[1], 7, "overflow") != 0 || read_reply(output[0], 7, 1, 1);
    failed |= is_stopped(daemon) || is_stopped(descendant);
    if (close_paused) failed |= set_paused(input[1], output[0], HPO_PAUSE, 1);
    else {
        failed |= check_blocked_process(input[1], output[0], workspace, 8);
        failed |= send_command(input[1], 9, "unexpected") != 0 || read_reply(output[0], 9, 0, 0);
        // JSON-looking output plus ordinary exit0 is no terminal program receipt.
        // The daemon remains alive, but a new action must not be dispatched.
        if (daemon > 0) failed |= kill(daemon, 0) != 0;
        failed |= set_paused(input[1], output[0], HPO_PAUSE, 0) || is_stopped(daemon);
        failed |= send_command(input[1], 10, "reply") != 0;
        // A transient error must leave the supervisor in charge until it can
        // positively reap both the detached daemon and its nested child.
        failed |= kill(owner, SIGUSR1) != 0;
    }
    struct timespec closing, closed;
    failed |= clock_gettime(CLOCK_MONOTONIC, &closing) != 0;
    close(input[1]); // Exact owned-control EOF is shutdown, not PID-based signaling.
    int status;
    failed |= waitpid(owner, &status, 0) != owner || !WIFEXITED(status)
        || WEXITSTATUS(status) != (close_paused ? 0 : 125);
    // Continued first, a paused tree ends on SIGTERM instead of waiting for the later SIGKILL.
    failed |= clock_gettime(CLOCK_MONOTONIC, &closed) != 0 || (close_paused && closed.tv_sec - closing.tv_sec > 1);
    unsigned char settled = 0;
    failed |= pread(proof, &settled, 1, 0) != 1 || settled != 1;
    if (daemon > 0) { errno = 0; failed |= kill(daemon, 0) != -1 || errno != ESRCH; }
    if (descendant > 0) { errno = 0; failed |= kill(descendant, 0) != -1 || errno != ESRCH; }
    close(output[0]); close(proof);
    if (unlink(proof_path) != 0) failed = 1;
    char path[4096];
    const char *markers[] = { "browser-owner-daemon.pid", "browser-owner-child.pid" };
    for (size_t index = 0; index < 2; index++) {
        if (snprintf(path, sizeof(path), "%s/%s", workspace, markers[index]) >= (int)sizeof(path)
            || unlink(path) != 0) failed = 1;
    }
    return failed;
}

static int clone_waiting_child(void *input)
{
    int descriptor = *(int *)input;
    unsigned char release;
    return read(descriptor, &release, 1) == 1 ? 0 : 1;
}

static int check_clone_reap_authority(void)
{
    int control[2];
    if (pipe2(control, O_CLOEXEC) != 0) return 1;
    const size_t stack_bytes = 64 * 1024;
    char *stack = malloc(stack_bytes);
    if (stack == NULL) { close(control[0]); close(control[1]); return 1; }
    // Exit signal zero makes this a Linux clone child omitted by a default
    // waitpid census. The production __WALL predicate must still see it.
    pid_t child = clone(clone_waiting_child, stack + stack_bytes, 0, &control[0]);
    if (child < 0) { free(stack); close(control[0]); close(control[1]); return 1; }
    int status;
    errno = 0;
    int failed = waitpid(child, &status, WNOHANG) != -1 || errno != ECHILD;
    failed |= reap_owned_children() != 0;
    unsigned char release = 1;
    failed |= write(control[1], &release, 1) != 1;
    failed |= reap_owned_children() != 1;
    // Cleanup remains independently authoritative if an assertion failed.
    errno = 0;
    pid_t reaped = waitpid(child, &status, __WALL);
    failed |= reaped != -1 || errno != ECHILD;
    close(control[0]); close(control[1]); free(stack);
    return failed;
}

int main(int argc, char **argv)
{
    if (argc != 3) return 1;
    alarm(20);
    return check_clone_reap_authority() || check_owner(argv[1], argv[2], 0) || check_owner(argv[1], argv[2], 1);
}
