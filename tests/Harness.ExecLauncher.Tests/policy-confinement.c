#define _GNU_SOURCE
#include <dirent.h>
#include <netinet/in.h>
#include <sys/types.h>
#include <sys/wait.h>
#define main launcher_main
#include "../../src/Harness.ExecLauncher/launcher.c"
#undef main

/* Sandbox policy grammar, revalidation and Landlock semantics for project
   worktree/setup roots, plus the unchanged agent-root confinement. The root
   lives outside /tmp: /tmp is a writable system rule and would mask denials. */

#define AGENT_A "11111111-1111-4111-8111-111111111111"
#define AGENT_B "22222222-2222-4222-8222-222222222222"
#define PROJECT_1 "33333333-3333-4333-8333-333333333333"
#define CONVERSATION_1 "44444444-4444-4444-8444-444444444444"
#define PROJECT_2 "55555555-5555-4555-8555-555555555555"

static char root[MAX_PATH_BYTES];
static int failures;

/* Setup paths never truncate silently. */
#define FORMAT_PATH(buffer, size, ...) do { \
        int formatted = snprintf((buffer), (size), __VA_ARGS__); \
        if (formatted < 0 || (size_t)formatted >= (size_t)(size)) exit(2); \
    } while (0)

static const char *at(const char *relative)
{
    static char paths[256][MAX_PATH_BYTES];
    static int next;
    char *path = paths[next++ % 256];
    if (relative[0] == '\0') FORMAT_PATH(path, MAX_PATH_BYTES, "%s", root);
    else FORMAT_PATH(path, MAX_PATH_BYTES, "%s/%s", root, relative);
    return path;
}

#define MEDIA_JOB ".harness-media/jobs/66666666-6666-4666-8666-666666666666"
#define P1 "projects/" PROJECT_1
#define WT1 P1 "/worktrees/" CONVERSATION_1
#define REPO1 P1 "/repo.git"

static void make_directories(const char *relative)
{
    char path[MAX_PATH_BYTES];
    FORMAT_PATH(path, sizeof(path), "%s", at(relative));
    for (char *cursor = path + strlen(root) + 1; ; cursor++) {
        if (*cursor == '/' || *cursor == '\0') {
            char saved = *cursor;
            *cursor = '\0';
            if (mkdir(path, 0775) != 0 && errno != EEXIST) {
                fprintf(stderr, "setup mkdir %s failed (errno %d)\n", path, errno);
                exit(2);
            }
            *cursor = saved;
            if (saved == '\0') break;
        }
    }
}

static void write_file(const char *path, const char *content, mode_t mode)
{
    int descriptor = open(path, O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, mode);
    if (descriptor < 0 || write(descriptor, content, strlen(content)) != (ssize_t)strlen(content)) {
        fprintf(stderr, "setup write %s failed (errno %d)\n", path, errno);
        exit(2);
    }
    close(descriptor);
    if (chmod(path, mode) != 0) exit(2);
}

static void copy_true(const char *relative_directory)
{
    char destination[MAX_PATH_BYTES];
    FORMAT_PATH(destination, sizeof(destination), "%s/true", at(relative_directory));
    int source = open("/usr/bin/true", O_RDONLY | O_CLOEXEC);
    int target = open(destination, O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, 0755);
    if (source < 0 || target < 0) exit(2);
    char buffer[65536];
    ssize_t count;
    while ((count = read(source, buffer, sizeof(buffer))) > 0)
        if (write(target, buffer, (size_t)count) != count) exit(2);
    close(source);
    close(target);
    if (count < 0 || chmod(destination, 0755) != 0) exit(2);
}

static void build_layout(void)
{
    const char *directories[] = {
        AGENT_A, AGENT_B,
        REPO1 "/objects", REPO1 "/refs/heads", REPO1 "/logs", REPO1 "/hooks",
        REPO1 "/worktrees/" CONVERSATION_1,
        WT1 "/src", WT1 "/.harness/plans", WT1 "/.harness/exec-output", WT1 "/.harness/exec-jobs",
        WT1 "/.home", WT1 "/.tmp", WT1 "/.tools/bin",
        P1 "/caches/npm", P1 "/caches/ccache",
        P1 "/classes/ro", P1 "/classes/rx", P1 "/classes/tmp",
        "projects/" PROJECT_2 "/repo.git", "projects/" PROJECT_2 "/worktrees",
        MEDIA_JOB
    };
    for (size_t index = 0; index < sizeof(directories) / sizeof(directories[0]); index++)
        make_directories(directories[index]);
    write_file(at(REPO1 "/HEAD"), "ref: refs/heads/main\n", 0644);
    write_file(at(WT1 "/src/main.c"), "int main(void) { return 0; }\n", 0644);
    write_file(at(WT1 "/src/remove-me"), "x\n", 0644);
    write_file(at(P1 "/regular-file"), "x\n", 0644);
    write_file(at("projects/" PROJECT_2 "/repo.git/HEAD"), "x\n", 0644);
    write_file(at(AGENT_B "/secret"), "x\n", 0644);
    copy_true(WT1 "/.tools/bin");
    copy_true(P1 "/classes/ro");
    copy_true(P1 "/classes/rx");
    copy_true(P1 "/classes/tmp");
    char link[MAX_PATH_BYTES];
    FORMAT_PATH(link, sizeof(link), "%s", at(P1 "/inner-link"));
    if (symlink(at(WT1 "/src"), link) != 0 && errno != EEXIST) exit(2);
    FORMAT_PATH(link, sizeof(link), "%s", at(P1 "/outer-link"));
    if (symlink(at("projects/" PROJECT_2), link) != 0 && errno != EEXIST) exit(2);
}

/* Runs launcher_main in a child with stdout/stderr captured; returns the exit
   code (or -1) and copies diagnostics for message assertions. */
static int run_main(char **arguments, char *diagnostics, size_t diagnostics_size)
{
    FILE *capture = tmpfile();
    if (capture == NULL) exit(2);
    pid_t child = fork();
    if (child < 0) exit(2);
    if (child == 0) {
        alarm(20);
        int input = open("/dev/null", O_RDONLY);
        if (input < 0 || dup2(input, STDIN_FILENO) < 0
            || dup2(fileno(capture), STDOUT_FILENO) < 0 || dup2(fileno(capture), STDERR_FILENO) < 0)
            _exit(2);
        int count = 0;
        while (arguments[count] != NULL) count++;
        _exit(launcher_main(count, arguments));
    }
    int status;
    while (waitpid(child, &status, 0) < 0)
        if (errno != EINTR) exit(2);
    rewind(capture);
    size_t length = fread(diagnostics, 1, diagnostics_size - 1, capture);
    diagnostics[length] = '\0';
    fclose(capture);
    return WIFEXITED(status) ? WEXITSTATUS(status) : -1;
}

static void expect_main(const char *name, char **arguments, int expected_status, const char *expected_text)
{
    char diagnostics[8192];
    int status = run_main(arguments, diagnostics, sizeof(diagnostics));
    if (status != expected_status || (expected_text != NULL && strstr(diagnostics, expected_text) == NULL)) {
        fprintf(stderr, "FAIL %s: status %d (expected %d), diagnostics: %s\n",
            name, status, expected_status, diagnostics);
        failures++;
    }
}

#define ARGS(...) ((char *[]){ "launcher", __VA_ARGS__, NULL })

static void check_grammar(void)
{
    char *wt = (char *)at(WT1);
    char *p1 = (char *)at(P1);
    char *agent = (char *)at(AGENT_A);
    expect_main("valid worktree policy", ARGS("--policy", "1", "rw", wt, wt, "exit 0"), 0, NULL);
    expect_main("valid project setup policy", ARGS("--policy", "1", "rw", p1, p1, "exit 0"), 0, NULL);
    expect_main("valid agent root", ARGS(agent, "exit 0"), 0, NULL);
    expect_main("count zero", ARGS("--policy", "0", wt, "exit 0"), 125, "invalid sandbox policy count");
    expect_main("count 33", ARGS("--policy", "33", "rw", wt, wt, "exit 0"), 125, "invalid sandbox policy count");
    expect_main("count leading zero", ARGS("--policy", "01", "rw", wt, wt, "exit 0"), 125, "invalid sandbox policy count");
    expect_main("count negative", ARGS("--policy", "-1", "rw", wt, wt, "exit 0"), 125, "invalid sandbox policy count");
    expect_main("count text", ARGS("--policy", "x", "rw", wt, wt, "exit 0"), 125, "invalid sandbox policy count");
    expect_main("count missing", ARGS("--policy"), 125, "invalid invocation");
    expect_main("missing entries", ARGS("--policy", "3", "rw", wt, wt, "exit 0"), 125, "invalid invocation");
    expect_main("unknown class", ARGS("--policy", "1", "rwx", wt, wt, "exit 0"), 125, "invalid sandbox policy class");
    expect_main("relative path", ARGS("--policy", "1", "rw", "projects/x", wt, "exit 0"), 125, "not canonical");
    char dotdot[MAX_PATH_BYTES], dot[MAX_PATH_BYTES], doubled[MAX_PATH_BYTES], trailing[MAX_PATH_BYTES];
    FORMAT_PATH(dotdot, sizeof(dotdot), "%s/../" PROJECT_1 "/worktrees", p1);
    FORMAT_PATH(dot, sizeof(dot), "%s/./worktrees", p1);
    FORMAT_PATH(doubled, sizeof(doubled), "%s//worktrees", p1);
    FORMAT_PATH(trailing, sizeof(trailing), "%s/", wt);
    expect_main("dot-dot component", ARGS("--policy", "1", "rw", dotdot, wt, "exit 0"), 125, "not canonical");
    expect_main("dot component", ARGS("--policy", "1", "rw", dot, wt, "exit 0"), 125, "not canonical");
    expect_main("empty component", ARGS("--policy", "1", "rw", doubled, wt, "exit 0"), 125, "not canonical");
    expect_main("trailing slash", ARGS("--policy", "1", "rw", trailing, wt, "exit 0"), 125, "not canonical");
    expect_main("symlink inside project", ARGS("--policy", "1", "rw", (char *)at(P1 "/inner-link"), wt, "exit 0"),
        125, "not its canonical location");
    expect_main("symlink to other project", ARGS("--policy", "1", "rw", (char *)at(P1 "/outer-link"), wt, "exit 0"),
        125, "not its canonical location");
    expect_main("other project", ARGS("--policy", "1", "ro", (char *)at("projects/" PROJECT_2), wt, "exit 0"),
        125, "outside the project");
    expect_main("agent root entry", ARGS("--policy", "1", "ro", agent, wt, "exit 0"), 125, "outside the project");
    expect_main("system entry", ARGS("--policy", "1", "rw", "/etc", wt, "exit 0"), 125, "outside the project");
    expect_main("projects directory entry", ARGS("--policy", "1", "ro", (char *)at("projects"), wt, "exit 0"),
        125, "outside the project");
    expect_main("missing path", ARGS("--policy", "1", "rw", (char *)at(P1 "/missing"), wt, "exit 0"),
        125, "sandbox policy path is unavailable");
    expect_main("regular file", ARGS("--policy", "1", "ro", (char *)at(P1 "/regular-file"), wt, "exit 0"),
        125, "not a directory");
    expect_main("duplicate entry", ARGS("--policy", "2", "ro", wt, "rw", wt, wt, "exit 0"), 125, "duplicated");
    expect_main("policy with agent workspace", ARGS("--policy", "1", "rw", wt, agent, "exit 0"),
        125, "outside the execution root");
    expect_main("no policy with worktree", ARGS(wt, "exit 0"), 125, "outside the execution root");
    expect_main("no policy with project", ARGS(p1, "exit 0"), 125, "outside the execution root");
    expect_main("no policy with projects", ARGS((char *)at("projects"), "exit 0"), 125, "outside the execution root");
    expect_main("no policy with nested agent path", ARGS((char *)at(AGENT_A "/sub"), "exit 0"), 125, NULL);
    make_directories(AGENT_A "/sub");
    expect_main("no policy with nested agent directory", ARGS((char *)at(AGENT_A "/sub"), "exit 0"),
        125, "outside the execution root");
    expect_main("policy with worktrees directory workspace",
        ARGS("--policy", "1", "rw", p1, (char *)at(P1 "/worktrees"), "exit 0"), 125, "outside the execution root");
    expect_main("git without policy", ARGS("--git", agent, "--version"), 125, "invalid invocation");
    expect_main("git without arguments", ARGS("--policy", "1", "rw", p1, "--git", p1), 125, "invalid invocation");
    expect_main("playwright after policy", ARGS("--policy", "1", "rw", wt, "--playwright", wt, "x"),
        125, "invalid invocation");
    expect_main("policy after mode", ARGS(wt, "--policy", "1", "rw", wt), 125, "invalid invocation");
    expect_main("repeated policy", ARGS("--policy", "1", "rw", wt, "--policy", "1", "rw", wt, wt, "x"),
        125, "invalid invocation");
    expect_main("interactive missing dimensions", ARGS("--policy", "1", "rw", wt, "--interactive", wt, "24", "x"),
        125, "invalid invocation");
    expect_main("removed playwright mode", ARGS("--playwright", agent, "x"), 125, "invalid invocation");
    expect_main("identity token", ARGS("--identity", "0123456789abcdef0123456789abcdef", agent, "exit 0"), 0, NULL);
    expect_main("identity with policy", ARGS("--identity", "0123456789abcdef0123456789abcdef",
        "--policy", "1", "rw", wt, wt, "exit 0"), 0, NULL);
    expect_main("identity short", ARGS("--identity", "0123", agent, "exit 0"), 125, "invalid launch identity");
    expect_main("identity uppercase", ARGS("--identity", "0123456789ABCDEF0123456789ABCDEF", agent, "exit 0"),
        125, "invalid launch identity");
    expect_main("identity missing", ARGS("--identity"), 125, "invalid launch identity");
    expect_main("identity after policy", ARGS("--policy", "1", "rw", wt, "--identity",
        "0123456789abcdef0123456789abcdef", wt, "exit 0"), 125, "invalid invocation");
    expect_main("no network with policy", ARGS("--no-network", "--policy", "1", "rw", wt, wt, "exit 0"), 0, NULL);
    expect_main("no network after policy", ARGS("--policy", "1", "rw", wt, "--no-network", wt, "exit 0"),
        125, "invalid invocation");
}

/* --exec runs an absolute program with separate argv strings, so the total argument
   size may exceed the 128 KiB bound of one shell command string. */
static void check_program_mode(void)
{
    char *wt = (char *)at(WT1);
    char *agent = (char *)at(AGENT_A);
    expect_main("program exit status", ARGS("--exec", agent, "/bin/sh", "-c", "exit 3"), 3, NULL);
    expect_main("program under policy", ARGS("--policy", "1", "rw", wt, "--exec", wt, "/bin/sh", "-c", "touch built"), 0, NULL);
    expect_main("program relative", ARGS("--exec", agent, "sh", "-c", "exit 0"), 125, "invalid invocation");
    expect_main("program missing", ARGS("--exec", agent), 125, "invalid invocation");
    enum { COUNT = 6000 };
    static char values[COUNT][48];
    static char *arguments[COUNT + 7];
    size_t next = 0;
    arguments[next++] = "launcher";
    arguments[next++] = "--exec";
    arguments[next++] = agent;
    arguments[next++] = "/bin/sh";
    arguments[next++] = "-c";
    arguments[next++] = "test \"$#\" -eq 5999 && test \"$1\" = ./src/components/feature/file00001.tsx";
    for (int index = 0; index < COUNT; index++) {
        FORMAT_PATH(values[index], sizeof(values[index]), "./src/components/feature/file%05d.tsx", index);
        arguments[next++] = values[index];
    }
    arguments[next] = NULL;
    expect_main("program with 240 KB of arguments", arguments, 0, NULL);
}

/* The media root (companion specification 16.3): one job directory is the only writable place, and
   hostile media can reach nothing else. Its shape is exact, it takes only an exact program, network
   is denied and resources are bounded with no argument asking for it. */
static void check_media_mode(void)
{
    char *job = (char *)at(MEDIA_JOB);
    char *agent = (char *)at(AGENT_A);
    expect_main("media writes its job directory",
        ARGS("--media-scratch", "--exec", job, "/bin/sh", "-c", "echo x > out && cat out >/dev/null && rm out"), 0, NULL);
    expect_main("media refuses an agent root", ARGS("--media-scratch", "--exec", agent, "/bin/true"), 125, "outside the execution root");
    expect_main("media refuses a non-canonical job",
        ARGS("--media-scratch", "--exec", (char *)at(".harness-media/jobs"), "/bin/true"), 125, "outside the execution root");
    expect_main("a job is not an agent root", ARGS("--exec", job, "/bin/true"), 125, "outside the execution root");
    expect_main("media takes no bare command", ARGS("--media-scratch", job, "true"), 125, "invalid invocation");
    expect_main("media takes no git", ARGS("--media-scratch", "--git", job, "status"), 125, "invalid invocation");

    char command[MAX_PATH_BYTES * 2];
    FORMAT_PATH(command, sizeof(command), "cat %s/%s/secret", root, AGENT_B);
    expect_main("media cannot read an agent's files", ARGS("--media-scratch", "--exec", job, "/bin/sh", "-c", command), 1, "Permission denied");
    FORMAT_PATH(command, sizeof(command), "echo x > %s/%s/stolen", root, AGENT_A);
    expect_main("media cannot write an agent's files", ARGS("--media-scratch", "--exec", job, "/bin/sh", "-c", command), 2, "Permission denied");
    expect_main("media has no /tmp", ARGS("--media-scratch", "--exec", job, "/bin/sh", "-c", "echo x > /tmp/harness-media-escape"), 2, "Permission denied");
    expect_main("media has no /proc", ARGS("--media-scratch", "--exec", job, "/bin/sh", "-c", "cat /proc/self/status"), 1, "Permission denied");
    expect_main("media has no /etc beyond the loader", ARGS("--media-scratch", "--exec", job, "/bin/sh", "-c", "cat /etc/passwd"), 1, "Permission denied");
    expect_main("media cannot run what it wrote",
        ARGS("--media-scratch", "--exec", job, "/bin/sh", "-c", "cp /bin/true ./t && ./t; code=$?; rm -f t; exit $code"), 126, NULL);
    expect_main("media address space is bounded", ARGS("--media-scratch", "--exec", job, "/bin/sh", "-c", "test \"$(ulimit -v)\" = 2097152"), 0, NULL);
    expect_main("media file size is bounded", ARGS("--media-scratch", "--exec", job, "/bin/sh", "-c", "test \"$(ulimit -f)\" -gt 0 && test \"$(ulimit -f)\" != unlimited"), 0, NULL);
    if (create_ruleset(NULL, 0, LANDLOCK_CREATE_RULESET_VERSION) >= 4) {
        int listener = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
        struct sockaddr_in address = { .sin_family = AF_INET, .sin_port = 0, .sin_addr.s_addr = htonl(INADDR_LOOPBACK) };
        socklen_t length = sizeof(address);
        if (listener < 0 || bind(listener, (struct sockaddr *)&address, sizeof(address)) != 0 || listen(listener, 1) != 0
            || getsockname(listener, (struct sockaddr *)&address, &length) != 0)
            exit(2);
        FORMAT_PATH(command, sizeof(command), "exec 3<>/dev/tcp/127.0.0.1/%d", ntohs(address.sin_port));
        expect_main("media has no network without asking", ARGS("--media-scratch", "--exec", job, "/bin/bash", "-c", command), 1, "Permission denied");
        close(listener);
    }
    if (access("/usr/bin/ffmpeg", X_OK) == 0) {
        expect_main("ffmpeg runs in the media root", ARGS("--media-scratch", "--exec", job, "/usr/bin/ffmpeg", "-nostdin", "-v", "error", "-y",
            "-f", "lavfi", "-i", "color=c=red:s=64x64", "-frames:v", "1", "output.png"), 0, NULL);
        expect_main("ffmpeg can compress in the media root", ARGS("--media-scratch", "--exec", job, "/usr/bin/ffmpeg", "-nostdin", "-v", "error", "-y",
            "-protocol_whitelist", "file", "-f", "png_pipe", "-i", "output.png", "-frames:v", "1", "-c:v", "libwebp", "-f", "webp", "output.webp"), 0, NULL);
        expect_main("ffmpeg can write sound in the media root", ARGS("--media-scratch", "--exec", job, "/usr/bin/ffmpeg", "-nostdin", "-v", "error", "-y",
            "-f", "lavfi", "-i", "sine=d=1", "-c:a", "libopus", "-f", "ogg", "sound.ogg"), 0, NULL);
        expect_main("ffmpeg can decode Ogg sound in the media root", ARGS("--media-scratch", "--exec", job, "/usr/bin/ffmpeg", "-nostdin", "-v", "error", "-y",
            "-protocol_whitelist", "file", "-f", "ogg", "-i", "sound.ogg", "-map", "0:a:0", "-ar", "48000", "-c:a", "pcm_s16le", "-f", "wav", "output.wav"), 0, NULL);
        FORMAT_PATH(command, sizeof(command), "%s/%s/secret", root, AGENT_B);
        // ffmpeg's own failure status, after it reported that the path could not be opened.
        expect_main("ffmpeg cannot be pointed outside", ARGS("--media-scratch", "--exec", job, "/usr/bin/ffmpeg", "-nostdin", "-v", "error",
            "-f", "image2", "-i", command, "output2.png"), 234, "Could not open file");
    } else fprintf(stderr, "SKIP ffmpeg in the media root: no /usr/bin/ffmpeg\n");
}

/* --no-network denies TCP connect (Landlock ABI 4); without it the same connect works. */
static void check_network(void)
{
    if (create_ruleset(NULL, 0, LANDLOCK_CREATE_RULESET_VERSION) < 4) {
        fprintf(stderr, "SKIP network restriction: Landlock ABI below 4\n");
        return;
    }
    int listener = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
    struct sockaddr_in address = { .sin_family = AF_INET, .sin_port = 0, .sin_addr.s_addr = htonl(INADDR_LOOPBACK) };
    socklen_t length = sizeof(address);
    if (listener < 0 || bind(listener, (struct sockaddr *)&address, sizeof(address)) != 0 || listen(listener, 8) != 0
        || getsockname(listener, (struct sockaddr *)&address, &length) != 0)
        exit(2);
    char command[128];
    FORMAT_PATH(command, sizeof(command), "exec 3<>/dev/tcp/127.0.0.1/%d", ntohs(address.sin_port));
    char *wt = (char *)at(WT1);
    char *agent = (char *)at(AGENT_A);
    expect_main("tcp connect allowed", ARGS("--policy", "1", "rw", wt, wt, command), 0, NULL);
    expect_main("tcp connect allowed in agent root", ARGS(agent, command), 0, NULL);
    expect_main("tcp connect denied", ARGS("--no-network", "--policy", "1", "rw", wt, wt, command), 1, "Permission denied");
    expect_main("tcp connect denied in agent root", ARGS("--no-network", agent, command), 1, "Permission denied");
    close(listener);
}

/* Policy semantics run inside one confined child per scenario. */
struct access_check {
    const char *name;
    int (*operation)(const char *path);
    const char *relative;
    int expected_errno; /* 0 = must succeed */
};

static int create_file(const char *path)
{
    int descriptor = open(path, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0644);
    if (descriptor < 0) return -1;
    close(descriptor);
    return 0;
}

static int read_directory(const char *path)
{
    DIR *directory = opendir(path);
    if (directory == NULL) return -1;
    closedir(directory);
    return 0;
}

static int read_file(const char *path)
{
    int descriptor = open(path, O_RDONLY | O_CLOEXEC);
    if (descriptor < 0) return -1;
    char byte;
    ssize_t count = read(descriptor, &byte, 1);
    close(descriptor);
    return count < 0 ? -1 : 0;
}

static int remove_file(const char *path)
{
    return unlink(path);
}

static int rename_file(const char *path)
{
    char target[MAX_PATH_BYTES];
    FORMAT_PATH(target, sizeof(target), "%s.renamed", path);
    return rename(path, target);
}

static int execute_file(const char *path)
{
    pid_t child = fork();
    if (child < 0) return -1;
    if (child == 0) {
        char *arguments[] = { (char *)path, NULL };
        execv(path, arguments);
        _exit(errno == EACCES ? 101 : 102);
    }
    int status;
    while (waitpid(child, &status, 0) < 0)
        if (errno != EINTR) return -1;
    if (WIFEXITED(status) && WEXITSTATUS(status) == 0) return 0;
    errno = WIFEXITED(status) && WEXITSTATUS(status) == 101 ? EACCES : EIO;
    return -1;
}

static int evaluate(const struct access_check *checks, size_t count)
{
    int failed = 0;
    for (size_t index = 0; index < count; index++) {
        const char *path = checks[index].relative[0] == '/' ? checks[index].relative : at(checks[index].relative);
        errno = 0;
        int result = checks[index].operation(path);
        int error = result == 0 ? 0 : errno;
        if (error != checks[index].expected_errno) {
            fprintf(stderr, "FAIL %s: errno %d (expected %d) for %s\n",
                checks[index].name, error, checks[index].expected_errno, path);
            failed = 1;
        }
    }
    return failed;
}

struct scenario {
    const char *name;
    const char *workspace;
    char **policy; /* NULL-terminated argv tail starting at "--policy", or NULL */
    const struct access_check *checks;
    size_t count;
};

static void run_scenario(const struct scenario *scenario)
{
    pid_t child = fork();
    if (child < 0) exit(2);
    if (child == 0) {
        alarm(20);
        if (scenario->policy != NULL) {
            int count = 0;
            while (scenario->policy[count] != NULL) count++;
            (void)parse_policy(count, scenario->policy, 0);
        }
        char workspace[MAX_PATH_BYTES];
        enter_workspace(at(scenario->workspace), workspace);
        if (policy_requested) open_policy_entries();
        apply_confinement(workspace);
        _exit(evaluate(scenario->checks, scenario->count));
    }
    int status;
    while (waitpid(child, &status, 0) < 0)
        if (errno != EINTR) exit(2);
    if (!WIFEXITED(status) || WEXITSTATUS(status) != 0) {
        fprintf(stderr, "FAIL scenario %s (status %d)\n", scenario->name, status);
        failures++;
    }
}

#define COUNT(array) (sizeof(array) / sizeof((array)[0]))

static void check_semantics(void)
{
    char *build_policy[] = {
        "--policy", "7",
        "rw", (char *)at(WT1),
        "ro", (char *)at(REPO1),
        "rw", (char *)at(REPO1 "/objects"),
        "rw", (char *)at(REPO1 "/refs"),
        "rw", (char *)at(REPO1 "/logs"),
        "rw", (char *)at(REPO1 "/worktrees/" CONVERSATION_1),
        "rw", (char *)at(P1 "/caches/npm"),
        NULL
    };
    const struct access_check build_checks[] = {
        { "build: write worktree", create_file, WT1 "/src/build-written", 0 },
        { "build: write objects", create_file, REPO1 "/objects/build-object", 0 },
        { "build: write refs", create_file, REPO1 "/refs/heads/build-ref", 0 },
        { "build: write worktree git dir", create_file, REPO1 "/worktrees/" CONVERSATION_1 "/index", 0 },
        { "build: create in repo root", create_file, REPO1 "/config", EACCES },
        { "build: create hook", create_file, REPO1 "/hooks/post-commit", EACCES },
        { "build: read repo file", read_file, REPO1 "/HEAD", 0 },
        { "build: write granted cache", create_file, P1 "/caches/npm/entry", 0 },
        { "build: write ungranted cache", create_file, P1 "/caches/ccache/entry", EACCES },
        { "build: read other project", read_directory, "projects/" PROJECT_2, EACCES },
        { "build: read other project repo", read_file, "projects/" PROJECT_2 "/repo.git/HEAD", EACCES },
        { "build: read agent root", read_directory, AGENT_A, EACCES },
        { "build: read other agent file", read_file, AGENT_B "/secret", EACCES },
        { "build: write system", create_file, "/etc/harness-policy-probe", EACCES },
        { "build: exec system", execute_file, "/usr/bin/true", 0 },
    };
    char *plan_policy[] = {
        "--policy", "8",
        "rx", (char *)at(WT1),
        "rw", (char *)at(WT1 "/.harness/plans"),
        "rw", (char *)at(WT1 "/.harness/exec-output"),
        "rw", (char *)at(WT1 "/.harness/exec-jobs"),
        "rw", (char *)at(WT1 "/.home"),
        "rw", (char *)at(WT1 "/.tmp"),
        "ro", (char *)at(REPO1),
        "ro", (char *)at(P1 "/caches"),
        NULL
    };
    const struct access_check plan_checks[] = {
        { "plan: write worktree source", create_file, WT1 "/src/plan-written", EACCES },
        { "plan: write worktree root", create_file, WT1 "/plan-root", EACCES },
        { "plan: unlink worktree file", remove_file, WT1 "/src/remove-me", EACCES },
        { "plan: rename worktree file", rename_file, WT1 "/src/main.c", EACCES },
        { "plan: write plans", create_file, WT1 "/.harness/plans/plan.md", 0 },
        { "plan: write exec-output", create_file, WT1 "/.harness/exec-output/out", 0 },
        { "plan: write exec-jobs", create_file, WT1 "/.harness/exec-jobs/job", 0 },
        { "plan: write home", create_file, WT1 "/.home/profile", 0 },
        { "plan: write tmp", create_file, WT1 "/.tmp/scratch", 0 },
        { "plan: write harness root", create_file, WT1 "/.harness/other", EACCES },
        { "plan: read worktree", read_file, WT1 "/src/main.c", 0 },
        { "plan: list worktree", read_directory, WT1, 0 },
        { "plan: exec worktree tool", execute_file, WT1 "/.tools/bin/true", 0 },
        { "plan: write objects", create_file, REPO1 "/objects/plan-object", EACCES },
        { "plan: write worktree git dir", create_file, REPO1 "/worktrees/" CONVERSATION_1 "/plan-index", EACCES },
        { "plan: read repo", read_file, REPO1 "/HEAD", 0 },
        { "plan: write cache", create_file, P1 "/caches/npm/plan-entry", EACCES },
        { "plan: read other project", read_directory, "projects/" PROJECT_2, EACCES },
    };
    char *class_policy[] = {
        "--policy", "3",
        "ro", (char *)at(P1 "/classes/ro"),
        "rx", (char *)at(P1 "/classes/rx"),
        "tmp", (char *)at(P1 "/classes/tmp"),
        NULL
    };
    const struct access_check class_checks[] = {
        { "class: exec ro", execute_file, P1 "/classes/ro/true", EACCES },
        { "class: read ro", read_file, P1 "/classes/ro/true", 0 },
        { "class: write ro", create_file, P1 "/classes/ro/new", EACCES },
        { "class: exec rx", execute_file, P1 "/classes/rx/true", 0 },
        { "class: write rx", create_file, P1 "/classes/rx/new", EACCES },
        { "class: exec tmp", execute_file, P1 "/classes/tmp/true", EACCES },
        { "class: write tmp", create_file, P1 "/classes/tmp/new", 0 },
        { "class: ungranted project dir", read_directory, P1 "/caches", EACCES },
    };
    const struct access_check agent_checks[] = {
        { "agent: write own root", create_file, AGENT_A "/agent-written", 0 },
        { "agent: read other agent", read_directory, AGENT_B, EACCES },
        { "agent: read other agent file", read_file, AGENT_B "/secret", EACCES },
        { "agent: read projects", read_directory, "projects", EACCES },
        { "agent: read worktree", read_file, WT1 "/src/main.c", EACCES },
    };
    const struct scenario scenarios[] = {
        { "build", WT1, build_policy, build_checks, COUNT(build_checks) },
        { "plan", WT1, plan_policy, plan_checks, COUNT(plan_checks) },
        { "classes", P1, class_policy, class_checks, COUNT(class_checks) },
        { "agent root", AGENT_A, NULL, agent_checks, COUNT(agent_checks) },
    };
    for (size_t index = 0; index < COUNT(scenarios); index++)
        run_scenario(&scenarios[index]);
}

static void check_git_mode(void)
{
    /* The sidecar supplies the hardened environment; mirror its config isolation
       so the host user's ~/.gitconfig (denied by Landlock) is not consulted. */
    if (setenv("GIT_CONFIG_NOSYSTEM", "1", 1) != 0 || setenv("GIT_CONFIG_GLOBAL", "/dev/null", 1) != 0
        || setenv("HOME", "/nonexistent", 1) != 0 || setenv("XDG_CONFIG_HOME", "/nonexistent", 1) != 0)
        exit(2);
    char *p1 = (char *)at(P1);
    char *created = (char *)at(P1 "/setup.git");
    char *outside = (char *)at("projects/" PROJECT_2 "/escape.git");
    expect_main("git version", ARGS("--policy", "1", "rw", p1, "--git", p1, "--version"), 0, "git version");
    expect_main("git init in project", ARGS("--policy", "1", "rw", p1, "--git", p1, "init", "--bare", "-q", created), 0, NULL);
    char head[MAX_PATH_BYTES];
    FORMAT_PATH(head, sizeof(head), "%s/HEAD", created);
    if (access(head, F_OK) != 0) {
        fprintf(stderr, "FAIL git init did not create %s\n", head);
        failures++;
    }
    char diagnostics[8192];
    int status = run_main(ARGS("--policy", "1", "rw", p1, "--git", p1, "init", "--bare", "-q", outside),
        diagnostics, sizeof(diagnostics));
    if (status == 0 || status == 125 || access(outside, F_OK) == 0) {
        fprintf(stderr, "FAIL git escaped its policy: status %d, diagnostics: %s\n", status, diagnostics);
        failures++;
    }
    /* Arguments are passed verbatim, never through a shell. */
    expect_main("git argument is not shell text",
        ARGS("--policy", "1", "rw", p1, "--git", p1, "--version;touch", "shell-escape"), 129, NULL);
    char escape[MAX_PATH_BYTES];
    FORMAT_PATH(escape, sizeof(escape), "%s/shell-escape", p1);
    if (access(escape, F_OK) == 0) {
        fprintf(stderr, "FAIL git argument reached a shell\n");
        failures++;
    }
}

int main(int argc, char **argv)
{
    if (argc != 2 || realpath(argv[1], root) == NULL) {
        fprintf(stderr, "usage: policy-confinement <test-root outside /tmp>\n");
        return 2;
    }
    if (strncmp(root, "/tmp/", 5) == 0 || strncmp(root, "/dev/shm/", 9) == 0) {
        fprintf(stderr, "policy-confinement root must be outside /tmp and /dev/shm\n");
        return 2;
    }
    execution_root = root;
    build_layout();
    check_grammar();
    check_network();
    check_program_mode();
    check_media_mode();
    check_semantics();
    check_git_mode();
    if (failures != 0) {
        fprintf(stderr, "%d policy confinement checks failed.\n", failures);
        return 1;
    }
    return 0;
}
