#define _GNU_SOURCE
#include <dirent.h>
#include <limits.h>
#include <sys/ptrace.h>
#include <sys/types.h>
#include <sys/wait.h>
static DIR *proof_opendir(const char *path);
static pid_t proof_fork(void);
#define opendir proof_opendir
#define fork proof_fork
#define main launcher_main
#include "../../src/Harness.ExecLauncher/launcher.c"
#undef main
#undef fork
#undef opendir

static int inspection_failure;
static int require_nondumpable;
static int close_supervisor_output;
static DIR *proof_opendir(const char *path)
{
    if (inspection_failure) { errno = EACCES; return NULL; }
    return opendir(path);
}
static pid_t proof_fork(void)
{
    /* The native supervisor guard, not Yama/seccomp policy, must protect proof
       authority before any untrusted child can run. */
    if (require_nondumpable && proof_owner == getpid() && proof_fd >= 0
        && prctl(PR_GET_DUMPABLE, 0, 0, 0, 0) != 0)
        _exit(93);
    pid_t child = fork();
    /* Simulate an independently drained/lost transport while the supervisor
       still owns live work. No production lifecycle state is changed. */
    if (child > 0 && close_supervisor_output && proof_owner == getpid())
        close(STDOUT_FILENO);
    return child;
}

static int try_forge(pid_t owner, const char *path)
{
    /* exec must reset command dumpability: the command is not accidentally
       protected instead of the owning supervisor. */
    if (prctl(PR_GET_DUMPABLE, 0, 0, 0, 0) != 1) return 1;
    errno = 0;
    if (fcntl(200, F_GETFD) != -1 || errno != EBADF) return 1;
    char parent_fd[128];
    int length = snprintf(parent_fd, sizeof(parent_fd), "/proc/%ld/fd/200", (long)owner);
    if (length < 1 || (size_t)length >= sizeof(parent_fd)) return 1;
    const char *targets[] = { path, parent_fd };
    for (size_t index = 0; index < sizeof(targets)/sizeof(targets[0]); index++) {
        int descriptor = open(targets[index], O_WRONLY | O_APPEND);
        if (descriptor >= 0) {
            unsigned char forged = 1;
            ssize_t count = write(descriptor, &forged, 1);
            close(descriptor);
            (void)count;
            return 1;
        }
        if (errno != EACCES && errno != EPERM) return 1;
    }
    errno = 0;
    if (ptrace(PTRACE_ATTACH, owner, NULL, NULL) == 0) {
        int status;
        if (waitpid(owner, &status, 0) == owner)
            (void)ptrace(PTRACE_DETACH, owner, NULL, NULL);
        return 1;
    }
    return errno == EPERM || errno == EACCES ? 0 : 1;
}

static int check_proof(const char *directory, const char *workspace, const char *executable,
    const char *name, const char *command, int expected_exit, int expected_proof,
    int cancel_after_drain, int unavailable, int protected)
{
    char path[4096];
    int length = snprintf(path, sizeof(path), "%s/proof", directory);
    if (length < 1 || (size_t)length >= sizeof(path)) return 1;
    int record = open(path, O_RDWR | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0600);
    int output[2];
    if (record < 0 || pipe2(output, O_CLOEXEC) != 0) return 1;
    pid_t supervisor = fork();
    if (supervisor < 0) return 1;
    if (supervisor == 0) {
        close(output[0]);
        if (dup2(output[1], STDOUT_FILENO) < 0) _exit(90);
        close(output[1]);
        int owned = fcntl(record, F_DUPFD_CLOEXEC, 200);
        close(record);
        if (owned != 200) _exit(90);
        proof_fd = owned; proof_owner = getpid();
        inspection_failure = unavailable; require_nondumpable = protected;
        close_supervisor_output = cancel_after_drain;
        if (protected) {
            if (setenv("HARNESS_TEST_PROOF_PATH", path, 1) != 0
                || setenv("HARNESS_TEST_EXECUTABLE", executable, 1) != 0) _exit(90);
            apply_landlock(workspace);
        }
        _exit(run_supervised_command(command));
    }
    close(output[1]);
    FILE *stream = fdopen(output[0], "r");
    long owned_pid = 0;
    int failed = stream == NULL || fscanf(stream, "%ld", &owned_pid) != 1 || owned_pid <= 0;
    if (stream != NULL && !failed) {
        int character;
        while ((character = fgetc(stream)) != EOF) { }
    }
    if (cancel_after_drain && !failed) {
        struct stat before;
        /* Output EOF does not imply completion of even the foreground command. */
        failed |= fstat(record, &before) != 0 || before.st_size != 0;
        failed |= kill((pid_t)owned_pid, 0) != 0;
        failed |= kill(supervisor, SIGTERM) != 0;
    }
    if (stream != NULL) fclose(stream);
    int status = 0;
    failed |= waitpid(supervisor, &status, 0) != supervisor;
    unsigned char byte = 255;
    struct stat after;
    failed |= !WIFEXITED(status) || WEXITSTATUS(status) != expected_exit;
    failed |= fstat(record, &after) != 0 || after.st_size != 1;
    failed |= pread(record, &byte, 1, 0) != 1 || byte != expected_proof;
    if (owned_pid > 0) {
        errno = 0;
        failed |= kill((pid_t)owned_pid, 0) != -1 || errno != ESRCH;
    }
    if (close(record) != 0 || unlink(path) != 0) failed = 1;
    if (failed) fprintf(stderr, "Process proof fixture failed: %s (exit=%d, proof=%u).\n", name,
        WIFEXITED(status) ? WEXITSTATUS(status) : -1, (unsigned)byte);
    return failed;
}

int main(int argc, char **argv)
{
    if (argc == 4 && strcmp(argv[1], "--attack") == 0) {
        char *end = NULL;
        errno = 0;
        long owner = strtol(argv[2], &end, 10);
        if (errno != 0 || end == argv[2] || *end != '\0' || owner < 1 || owner > INT_MAX) return 1;
        return try_forge((pid_t)owner, argv[3]);
    }
    if (argc != 3) return 1;
    char executable[4096];
    if (realpath(argv[0], executable) == NULL) return 1;
    alarm(30);
    if (check_proof(argv[1],argv[2],executable,"success","printf '%s\\n' \"$$\"; exit 0",0,1,0,0,0)
        || check_proof(argv[1],argv[2],executable,"explicit exit125","printf '%s\\n' \"$$\"; exit 125",125,1,0,0,0)
        || check_proof(argv[1],argv[2],executable,"nonzero","printf '%s\\n' \"$$\"; exit 7",7,1,0,0,0)
        || check_proof(argv[1],argv[2],executable,"inspection unknown","printf '%s\\n' \"$$\"; exit 0",125,0,0,1,0)
        || check_proof(argv[1],argv[2],executable,"background descendants","sleep 20 & printf '%s\\n' \"$!\"; exit 0",125,1,0,0,0)
        || check_proof(argv[1],argv[2],executable,"drained output still running","printf '%s\\n' \"$$\"; exec 1>&- 2>&-; exec sleep 20",143,1,1,0,0)
        || check_proof(argv[1],argv[2],executable,"cancel with descendants","sleep 20 >/dev/null 2>&1 & printf '%s\\n' \"$!\"; exec 1>&- 2>&-; wait",143,1,1,0,0)
        || check_proof(argv[1],argv[2],executable,"protected authority",
            "printf '%s\\n' \"$$\"; printf 'Harness interactive cleanup confirmed all owned descendants stopped.\\n'; "
            "if ! \"$HARNESS_TEST_EXECUTABLE\" --attack \"$PPID\" \"$HARNESS_TEST_PROOF_PATH\"; then exit 91; fi; exit 125",
            125,1,0,0,1)) return 1;
    return 0;
}
