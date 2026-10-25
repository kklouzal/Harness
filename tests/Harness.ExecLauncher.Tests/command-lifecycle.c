#define _GNU_SOURCE
#include <dirent.h>
#include <stdio.h>
#include <sys/types.h>
#include <sys/wait.h>
static pid_t lifecycle_waitpid(pid_t pid, int *status, int options);
static int lifecycle_waitid(idtype_t type, id_t id, siginfo_t *state, int options);
static pid_t lifecycle_fork(void);
static DIR *lifecycle_opendir(const char *path);
static FILE *lifecycle_fopen(const char *path, const char *mode);
static struct dirent *lifecycle_readdir(DIR *directory);
#define waitpid lifecycle_waitpid
#define waitid lifecycle_waitid
#define fork lifecycle_fork
#define opendir lifecycle_opendir
#define fopen lifecycle_fopen
#define readdir lifecycle_readdir
#define main launcher_main
#include "../../src/Harness.ExecLauncher/launcher.c"
#undef main
#undef waitpid
#undef waitid
#undef fork
#undef opendir
#undef fopen
#undef readdir

static int shutdown_after_empty_wait;
static int inspection_failure;
static int forbid_command_start;
static int entry_inspection_failure;
static int directory_iteration_failure;
static int reap_override;
static FILE *lifecycle_fopen(const char *path, const char *mode)
{
    if (entry_inspection_failure) {
        errno = entry_inspection_failure == 2 ? ENOENT : EACCES;
        return NULL;
    }
    return fopen(path, mode);
}
static struct dirent *lifecycle_readdir(DIR *directory)
{
    if (directory_iteration_failure) {
        errno = EIO;
        return NULL;
    }
    return readdir(directory);
}
static pid_t lifecycle_fork(void)
{
    if (forbid_command_start)
        _exit(1);
    return fork();
}
static DIR *lifecycle_opendir(const char *path)
{
    if (inspection_failure) {
        errno = EACCES;
        return NULL;
    }
    return opendir(path);
}
static pid_t lifecycle_waitpid(pid_t pid, int *status, int options)
{
    if (pid == -1 && (options & __WALL) != 0 && reap_override != 0) {
        if (reap_override == 1) { reap_override = 0; errno = EINTR; return -1; }
        if (reap_override == 2) { errno = EIO; return -1; }
        return 0;
    }
    return waitpid(pid, status, options);
}
static int lifecycle_waitid(idtype_t type, id_t id, siginfo_t *state, int options)
{
    int result = waitid(type, id, state, options);
    if (shutdown_after_empty_wait && result == 0 && state->si_pid == 0) {
        shutdown_after_empty_wait = 0;
        // Precisely the former lost-wakeup boundary: the child is still live,
        // and shutdown arrives after the reap but before waiting for a signal.
        if (kill(getpid(), SIGTERM) != 0)
            _exit(1);
    }
    return result;
}

static int check_no_child_cleanup_acknowledgment(int supervisor)
{
    FILE *diagnostics = tmpfile();
    if (diagnostics == NULL)
        return 1;
    pid_t child = fork();
    if (child < 0)
        return 1;
    if (child == 0) {
        if (dup2(fileno(diagnostics), STDERR_FILENO) < 0)
            _exit(1);
        if (supervisor == 2)
            _exit(confirm_interactive_cleanup(getpid()) ? 0 : 1);
        interactive_owner = supervisor ? getpid() : getppid();
        errno = EINVAL;
        fail("test setup failure before command creation");
    }
    int status;
    if (waitpid(child, &status, 0) != child || !WIFEXITED(status)
        || WEXITSTATUS(status) != (supervisor == 2 ? 0 : 125))
        return 1;
    rewind(diagnostics);
    char output[1024];
    size_t count = fread(output, 1, sizeof(output) - 1, diagnostics);
    output[count] = '\0';
    fclose(diagnostics);
    return (strstr(output, INTERACTIVE_CLEANUP_CONFIRMED "\n") != NULL) != (supervisor != 0);
}

static int check_shutdown_wait_boundary(void)
{
    pid_t supervisor = fork();
    if (supervisor < 0)
        return 1;
    if (supervisor == 0) {
        shutdown_after_empty_wait = 1;
        _exit(run_supervised_command("exec sleep 30"));
    }
    int status;
    return waitpid(supervisor, &status, 0) != supervisor ||
        !WIFEXITED(status) || WEXITSTATUS(status) != 143;
}

static int check_shutdown_before_start(void)
{
    pid_t supervisor = fork();
    if (supervisor < 0)
        return 1;
    if (supervisor == 0) {
        forbid_command_start = 1;
        request_stop(SIGTERM);
        _exit(run_supervised_command("exit 0"));
    }
    int status;
    return waitpid(supervisor, &status, 0) != supervisor ||
        !WIFEXITED(status) || WEXITSTATUS(status) != 143;
}

static int check_command(const char *command, int expected, int cancel)
{
    int output[2];
    if (pipe(output) != 0)
        return 1;
    pid_t supervisor = fork();
    if (supervisor < 0)
        return 1;
    if (supervisor == 0) {
        close(output[0]);
        if (dup2(output[1], STDOUT_FILENO) < 0)
            _exit(1);
        close(output[1]);
        _exit(run_supervised_command(command));
    }
    close(output[1]);
    FILE *stream = fdopen(output[0], "r");
    long owned_pid = 0;
    if (stream == NULL || fscanf(stream, "%ld", &owned_pid) != 1 || owned_pid <= 0)
        return 1;
    if (cancel && kill(supervisor, SIGTERM) != 0)
        return 1;
    int status;
    if (waitpid(supervisor, &status, 0) != supervisor)
        return 1;
    fclose(stream);
    if (!WIFEXITED(status) || WEXITSTATUS(status) != expected)
        return 1;
    errno = 0;
    return kill((pid_t)owned_pid, 0) != -1 || errno != ESRCH;
}

int main(void)
{
    // Bounded, benign child lifecycle checks; no live Harness processes used.
    alarm(20);
    reap_override = 1;
    if (!reap_owned_children()) return 1; // An interrupted read retries actual authority.
    reap_override = 2;
    if (reap_owned_children()) return 1; // Unknown wait errors never mean no children.
    reap_override = 3;
    if (reap_owned_children()) return 1; // WNOHANG zero remains unconfirmed.
    reap_override = 0;
    if (check_no_child_cleanup_acknowledgment(1) || check_no_child_cleanup_acknowledgment(0)
        || check_no_child_cleanup_acknowledgment(2))
        return 1;
    pid_t parent;
    char state;
    if (process_info(getpid(), &parent, &state) != 1)
        return 1;
    entry_inspection_failure = 1;
    if (process_info(getpid(), &parent, &state) != -1 || signal_children(getpid(), 0) != -1)
        return 1;
    entry_inspection_failure = 2;
    if (process_info(getpid(), &parent, &state) != 0)
        return 1;
    entry_inspection_failure = 0;
    directory_iteration_failure = 1;
    if (signal_children(getpid(), 0) != -1)
        return 1;
    directory_iteration_failure = 0;
    if (check_shutdown_before_start())
        return 1;
    if (check_shutdown_wait_boundary())
        return 1;
    inspection_failure = 1;
    if (check_command("printf '%s\\n' \"$$\"; exit 0", 125, 0))
        return 1;
    inspection_failure = 0;
    if (check_command("printf '%s\\n' \"$$\"; exit 7", 7, 0))
        return 1;
    if (check_command("sleep 30 & printf '%s\\n' \"$!\"", 125, 0))
        return 1;
    if (check_command("sleep 30 & printf '%s\\n' \"$!\"; exit 7", 7, 0))
        return 1;
    if (check_command("printf '%s\\n' \"$$\"; exec sleep 30", 143, 1))
        return 1;
    if (check_command("sleep 30 & printf '%s\\n' \"$!\"; wait", 143, 1))
        return 1;
    if (check_command("sleep 0.1 & printf '%s\\n' \"$!\"; wait", 0, 0))
        return 1;
    return 0;
}
