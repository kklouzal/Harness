#define _GNU_SOURCE
// Isolated relay ordering check: child exit is observed one poll before EOF.
// Only the relay is exercised; no commands, signals, or sandbox operations run.
// Unavailable process inspection must report unconfirmed cleanup, not success.
#include <dirent.h>
#include <poll.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <unistd.h>
static pid_t review_waitpid(pid_t pid, int *status, int options);
static int review_waitid(idtype_t type, id_t id, siginfo_t *state, int options);
static int review_poll(struct pollfd *fds, nfds_t count, int timeout);
static ssize_t review_read(int fd, void *buffer, size_t count);
static DIR *review_opendir(const char *path);
#define waitpid review_waitpid
#define waitid review_waitid
#define poll review_poll
#define read review_read
#define opendir review_opendir
#define main launcher_main
#include "../../src/Harness.ExecLauncher/launcher.c"
#undef main
static int wait_calls;
static int poll_calls;
static pid_t review_waitpid(pid_t pid, int *status, int options)
{
    (void)options;
    if (++wait_calls == 2) { *status = 0; return pid; }
    errno = ECHILD;
    return -1;
}
static int review_waitid(idtype_t type, id_t id, siginfo_t *state, int options)
{
    (void)type; (void)id; (void)options;
    wait_calls++;
    memset(state, 0, sizeof(*state));
    state->si_pid = 42;
    state->si_code = CLD_EXITED;
    return 0;
}
static int review_poll(struct pollfd *fds, nfds_t count, int timeout)
{
    (void)count; (void)timeout;
    if (++poll_calls == 1) return 0;
    fds[0].revents = POLLIN;
    return 1;
}
static ssize_t review_read(int fd, void *buffer, size_t count)
{
    (void)fd; (void)buffer; (void)count;
    return 0;
}
static DIR *review_opendir(const char *path)
{
    (void)path;
    return NULL;
}
int main(void)
{
    int descriptors[2];
    if (pipe(descriptors) != 0) return 1;
    FILE *diagnostics = tmpfile();
    if (diagnostics == NULL) return 1;
    int saved_stderr = dup(STDERR_FILENO);
    if (saved_stderr < 0 || dup2(fileno(diagnostics), STDERR_FILENO) < 0) return 1;
    int result = relay_interactive(42, descriptors[0]);
    fflush(stderr);
    if (dup2(saved_stderr, STDERR_FILENO) < 0) return 1;
    close(saved_stderr);
    close(descriptors[1]);
    rewind(diagnostics);
    char output[4096];
    size_t size = fread(output, 1, sizeof(output) - 1, diagnostics);
    output[size] = '\0';
    fclose(diagnostics);
    return result == 125 && wait_calls == 3 && poll_calls == 2
        && strstr(output, "\n" INTERACTIVE_CLEANUP_UNCONFIRMED "\n") != NULL ? 0 : 1;
}
