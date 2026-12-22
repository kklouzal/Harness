#define _GNU_SOURCE
#include <sys/ptrace.h>
#include <sys/types.h>
#include <sys/wait.h>
static pid_t boundary_fork(void);
#define fork boundary_fork
#define main launcher_main
#include "../../src/Harness.ExecLauncher/launcher.c"
#undef main
#undef fork

static pid_t boundary_fork(void)
{
    /* The owner, not the deployment's incidental Yama policy, must protect
       diagnostic descriptors and cleanup authority before child creation. */
    if (prctl(PR_GET_DUMPABLE, 0, 0, 0, 0) != 0) _exit(93);
    return fork();
}

static int attack_parent(pid_t owner)
{
    /* The shell's exec restores normal child dumpability/debugger support. */
    if (prctl(PR_GET_DUMPABLE, 0, 0, 0, 0) != 1) return 1;
    char path[128];
    int length = snprintf(path, sizeof(path), "/proc/%ld/fd/2", (long)owner);
    if (length < 1 || (size_t)length >= sizeof(path)) return 1;
    int descriptor = open(path, O_WRONLY);
    if (descriptor >= 0) { close(descriptor); return 1; }
    if (errno != EACCES && errno != EPERM) return 1;
    if (ptrace(PTRACE_ATTACH, owner, NULL, NULL) == 0) {
        int status;
        if (waitpid(owner, &status, 0) == owner)
            (void)ptrace(PTRACE_DETACH, owner, NULL, NULL);
        return 1;
    }
    return errno == EACCES || errno == EPERM ? 0 : 1;
}

/* A process whose parent exits is adopted by the supervisor, which reaps it while
   the command still runs instead of keeping its zombie. */
static const char *const adopted_child_command =
    "p=$( (sleep 0.1 >/dev/null 2>&1 & echo $!) ); test -n \"$p\" || exit 1; "
    "for i in 1 2 3 4 5 6 7 8 9 10; do test -e \"/proc/$p\" || exit 0; sleep 0.2; done; exit 1";

static int check_supervisor(const char *workspace, const char *executable, const char *command, int interactive)
{
    int input[2];
    if (pipe2(input, O_CLOEXEC) != 0) return 1;
    pid_t owner = fork();
    if (owner < 0) return 1;
    if (owner == 0) {
        close(input[1]);
        if (dup2(input[0], STDIN_FILENO) < 0) _exit(90);
        close(input[0]);
        if (setenv("HARNESS_TEST_SUPERVISOR_EXECUTABLE", executable, 1) != 0) _exit(90);
        if (interactive) _exit(run_interactive(workspace, "24", "80", command));
        apply_landlock(workspace);
        _exit(run_supervised_command(command));
    }
    close(input[0]);
    int status = 0;
    pid_t waited;
    do { waited = waitpid(owner, &status, 0); } while (waited < 0 && errno == EINTR);
    close(input[1]);
    if (waited != owner || !WIFEXITED(status) || WEXITSTATUS(status) != 0) {
        fprintf(stderr, "Supervisor boundary failed (%s, status %d).\n", interactive ? "interactive" : "foreground", status);
        return 1;
    }
    return 0;
}

int main(int argc, char **argv)
{
    if (argc == 3 && strcmp(argv[1], "--attack") == 0)
        return attack_parent((pid_t)strtol(argv[2], NULL, 10));
    if (argc != 2) return 1;
    char executable[4096];
    if (realpath(argv[0], executable) == NULL) return 1;
    alarm(30);
    const char *attack = "\"$HARNESS_TEST_SUPERVISOR_EXECUTABLE\" --attack \"$PPID\"";
    int failed = 0;
    for (int interactive = 0; interactive <= 1; interactive++) {
        failed |= check_supervisor(argv[1], executable, attack, interactive);
        failed |= check_supervisor(argv[1], executable, adopted_child_command, interactive);
    }
    return failed;
}
