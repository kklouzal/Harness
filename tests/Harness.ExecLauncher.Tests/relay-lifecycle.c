#define _GNU_SOURCE
// Isolated relay ordering check: child exit is observed one poll before EOF.
// Only the relay is exercised; no commands, signals, or sandbox operations run.
#include <dirent.h>
#include <poll.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <unistd.h>
static pid_t review_waitpid(pid_t pid, int *status, int options);
static int review_poll(struct pollfd *fds, nfds_t count, int timeout);
static ssize_t review_read(int fd, void *buffer, size_t count);
static DIR *review_opendir(const char *path);
#define waitpid review_waitpid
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
    if (++wait_calls == 1) { *status = 0; return pid; }
    errno = ECHILD;
    return -1;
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
    int result = relay_interactive(42, descriptors[0]);
    close(descriptors[1]);
    return result == 0 && wait_calls == 1 && poll_calls == 2 ? 0 : 1;
}
