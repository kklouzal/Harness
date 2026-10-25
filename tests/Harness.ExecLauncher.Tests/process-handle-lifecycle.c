#define _GNU_SOURCE
#include <dirent.h>
#include <stdarg.h>
#include <sys/types.h>
#include <unistd.h>

static long controlled_syscall(long number, ...);
static struct dirent *controlled_readdir(DIR *directory);
static int forbidden_numeric_signal(pid_t pid, int signal_number);
#define syscall controlled_syscall
#define readdir controlled_readdir
#define kill forbidden_numeric_signal
#define main launcher_main
#include "../../src/Harness.ExecLauncher/launcher.c"
#undef main
#undef kill
#undef readdir
#undef syscall

// This is a deterministic protocol-order oracle, not a fabricated kernel PID
// wrap test. The handle records identity at open; the numeric slot may change
// during inspection. Existing native lifecycle tests execute the real syscalls.
static int emitted;
static int match_result;
static int open_error;
static int signal_error;
static int recycle_during_inspection;
static int numeric_identity;
static int held_identity;
static int opened_handle;
static int open_calls;
static int match_calls;
static int signal_calls;
static int numeric_signal_calls;
static int delivered_identity;
static int expected_signal;

static struct dirent *controlled_readdir(DIR *directory)
{
    (void)directory;
    static struct dirent entry;
    if (emitted++) return NULL;
    strcpy(entry.d_name, "424242");
    return &entry;
}

static int forbidden_numeric_signal(pid_t pid, int signal_number)
{
    (void)pid;
    (void)signal_number;
    numeric_signal_calls++;
    errno = EPERM;
    return -1;
}

static long controlled_syscall(long number, ...)
{
    va_list arguments;
    va_start(arguments, number);
    if (number == SYS_pidfd_open) {
        pid_t pid = va_arg(arguments, pid_t);
        int flags = va_arg(arguments, int);
        va_end(arguments);
        open_calls++;
        if (pid != 424242 || flags != 0) return -1;
        if (open_error) { errno = open_error; return -1; }
        held_identity = numeric_identity;
        opened_handle = open("/dev/null", O_RDONLY | O_CLOEXEC);
        return opened_handle;
    }
    if (number == SYS_pidfd_send_signal) {
        int descriptor = va_arg(arguments, int);
        int signal_number = va_arg(arguments, int);
        void *information = va_arg(arguments, void *);
        int flags = va_arg(arguments, int);
        va_end(arguments);
        signal_calls++;
        if (descriptor != opened_handle || signal_number != expected_signal || information != NULL || flags != 0) {
            errno = EINVAL;
            return -1;
        }
        if (signal_error) { errno = signal_error; return -1; }
        if (held_identity != numeric_identity) { errno = ESRCH; return -1; }
        delivered_identity = held_identity;
        return 0;
    }
    va_end(arguments);
    errno = ENOSYS;
    return -1;
}

static int inspect_process(pid_t pid, pid_t expected)
{
    match_calls++;
    if (pid != 424242 || expected != 7 || opened_handle < 0 || fcntl(opened_handle, F_GETFD) < 0)
        return -1;
    if (recycle_during_inspection) numeric_identity++;
    return match_result;
}

static int check_case(int match, int opening_error, int delivery_error, int recycle, int signal_number,
    int expected_result, int expected_matches, int expected_signals)
{
    emitted = 0;
    match_result = match;
    open_error = opening_error;
    signal_error = delivery_error;
    recycle_during_inspection = recycle;
    numeric_identity = 1;
    held_identity = 0;
    opened_handle = -1;
    open_calls = match_calls = signal_calls = numeric_signal_calls = delivered_identity = 0;
    expected_signal = signal_number;
    int result = signal_matching_processes(7, signal_number, inspect_process, "test ");
    int failed = result != expected_result || open_calls != 1 || match_calls != expected_matches
        || signal_calls != expected_signals || numeric_signal_calls != 0;
    if (opened_handle >= 0) {
        errno = 0;
        failed |= fcntl(opened_handle, F_GETFD) != -1 || errno != EBADF;
    }
    failed |= delivered_identity != (expected_result == 1 ? 1 : 0);
    if (failed)
        fprintf(stderr, "Process-handle fixture failed (match=%d, open=%d, signal=%d, recycle=%d, result=%d).\n",
            match, opening_error, delivery_error, recycle, result);
    return failed;
}

int main(void)
{
    (void)forbidden_numeric_signal; // Also compile cleanly when production has no numeric kill path.
    alarm(5);
    return check_case(1, 0, 0, 0, SIGTERM, 1, 1, 1)
        || check_case(1, 0, 0, 0, 0, 1, 1, 1)
        || check_case(0, 0, 0, 0, SIGTERM, 0, 1, 0)
        || check_case(-1, 0, 0, 0, SIGTERM, -1, 1, 0)
        || check_case(1, ESRCH, 0, 0, SIGTERM, 0, 0, 0)
        || check_case(1, EMFILE, 0, 0, SIGTERM, -1, 0, 0)
        || check_case(1, 0, ESRCH, 0, SIGTERM, 0, 1, 1)
        || check_case(1, 0, EPERM, 0, SIGTERM, -1, 1, 1)
        || check_case(1, 0, 0, 1, SIGTERM, 0, 1, 1);
}
