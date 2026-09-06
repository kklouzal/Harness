#define _GNU_SOURCE
#include <dirent.h>
#include <sys/types.h>
#include <sys/wait.h>
static pid_t lifecycle_waitpid(pid_t pid, int *status, int options);
static pid_t lifecycle_fork(void);
static DIR *lifecycle_opendir(const char *path);
#define waitpid lifecycle_waitpid
#define fork lifecycle_fork
#define opendir lifecycle_opendir
#define main launcher_main
#include "../../src/Harness.ExecLauncher/launcher.c"
#undef main
#undef waitpid
#undef fork
#undef opendir

static int shutdown_after_empty_wait;
static int inspection_failure;
static int forbid_command_start;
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
    pid_t result = waitpid(pid, status, options);
    if (shutdown_after_empty_wait && result == 0) {
        shutdown_after_empty_wait = 0;
        // Precisely the former lost-wakeup boundary: the child is still live,
        // and shutdown arrives after the reap but before waiting for a signal.
        if (kill(getpid(), SIGTERM) != 0)
            _exit(1);
    }
    return result;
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
