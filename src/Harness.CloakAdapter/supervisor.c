#define _GNU_SOURCE
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <linux/stat.h>
#include <signal.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

_Static_assert(sizeof(struct statx) == 256, "Cloak managed statx layout size");
_Static_assert(offsetof(struct statx, stx_mask) == 0, "Cloak managed statx mask offset");
_Static_assert(offsetof(struct statx, stx_mode) == 28, "Cloak managed statx mode offset");
_Static_assert(offsetof(struct statx, stx_ino) == 32, "Cloak managed statx inode offset");
_Static_assert(offsetof(struct statx, stx_dev_major) == 136, "Cloak managed statx device offset");
_Static_assert(offsetof(struct statx, stx_dev_minor) == 140, "Cloak managed statx device offset");

/* Trusted pinned Node/ordinary-ffmpeg topology, not an arbitrary-command
 * sandbox. The separate supervisor never joins the child's session. WNOWAIT
 * retains that exact leader PID until all descendants are joined; numeric
 * process-group signals therefore cannot target a recycled session. */
static volatile sig_atomic_t stop_requested;
static void request_stop(int signal_number) { (void)signal_number; stop_requested = 1; }
static long long milliseconds(void) {
    struct timespec time;
    if (clock_gettime(CLOCK_MONOTONIC, &time) != 0) return -1;
    return (long long)time.tv_sec * 1000 + time.tv_nsec / 1000000;
}
static void pause_control(void) {
    struct timespec delay = { .tv_sec = 0, .tv_nsec = 50000000 };
    while (nanosleep(&delay, &delay) != 0 && errno == EINTR) { }
}
static int write_state(int descriptor, char state) {
    return pwrite(descriptor, &state, 1, 0) == 1 && fsync(descriptor) == 0 ? 0 : -1;
}
static int publish_settled(int descriptor, int status) {
    bool warned = false;
    while (write_state(descriptor, 'S') != 0) {
        if (!warned) {
            fputs("Cloak supervisor processes are settled but proof publication remains held.\n", stderr);
            warned = true;
        }
        pause_control();
    }
    if (close(descriptor) != 0) return 125;
    return status;
}
static int read_control(int descriptor) {
    char bytes[2];
    struct stat metadata;
    if (fstat(descriptor, &metadata) != 0 || !S_ISREG(metadata.st_mode)
        || metadata.st_size != 2 || metadata.st_nlink != 1
        || pread(descriptor, bytes, sizeof(bytes), 0) != (ssize_t)sizeof(bytes)
        || (bytes[0] != '0' && bytes[0] != 'R' && bytes[0] != 'S')
        || (bytes[1] != '0' && bytes[1] != 'C')) return -1;
    return bytes[1] == 'C';
}
static int observe_leader(pid_t child, bool *exited, int *status) {
    siginfo_t information = {0};
    if (waitid(P_PID, (id_t)child, &information, WEXITED | WNOHANG | WNOWAIT) != 0) return -1;
    if (information.si_pid == child) {
        *exited = true;
        *status = information.si_code == CLD_EXITED ? information.si_status : 128 + information.si_status;
    }
    return 0;
}
static int read_metadata(const char *path, char *bytes, size_t capacity) {
    int descriptor = open(path, O_RDONLY | O_CLOEXEC | O_NOFOLLOW);
    if (descriptor < 0) return errno == ENOENT || errno == ESRCH ? 0 : -1;
    size_t length = 0;
    while (length < capacity - 1) {
        ssize_t count = read(descriptor, bytes + length, capacity - 1 - length);
        if (count < 0 && errno == EINTR) continue;
        if (count < 0) { close(descriptor); return -1; }
        if (count == 0) break;
        length += (size_t)count;
    }
    char extra;
    ssize_t count = read(descriptor, &extra, 1);
    int close_result = close(descriptor);
    if (count != 0 || close_result != 0) return -1;
    bytes[length] = '\0';
    return 1;
}
static int inspect_and_reap(pid_t child, bool leader_exited, int *other_members) {
    DIR *directory = opendir("/proc");
    if (!directory) return -1;
    int result = 0, examined = 0;
    *other_members = 0;
    long long start = milliseconds();
    if (start < 0) { closedir(directory); return -1; }
    struct dirent *entry;
    errno = 0;
    while ((entry = readdir(directory)) != NULL) {
        char *end;
        errno = 0;
        long numeric = strtol(entry->d_name, &end, 10);
        if (errno || *end || numeric <= 0 || numeric > 2147483647L) { errno = 0; continue; }
        long long current = milliseconds();
        if (++examined > 65536 || current < 0 || current - start > 1000) { result = -1; break; }
        char path[64], bytes[4097];
        if (snprintf(path, sizeof(path), "/proc/%ld/stat", numeric) >= (int)sizeof(path)) { result = -1; break; }
        int read_result = read_metadata(path, bytes, sizeof(bytes));
        if (read_result < 0) { result = -1; break; }
        if (!read_result) { errno = 0; continue; }
        char *marker = strrchr(bytes, ')');
        char state;
        long parent, group, session;
        if (!marker || sscanf(marker + 1, " %c %ld %ld %ld", &state, &parent, &group, &session) != 4) { result = -1; break; }
        if (group != child) { errno = 0; continue; }
        if (session != child) { result = -1; break; }
        if (numeric == child) { errno = 0; continue; }
        if (leader_exited && parent == getpid() && state == 'Z') {
            int status;
            pid_t reaped = waitpid((pid_t)numeric, &status, WNOHANG);
            if (reaped < 0) { result = -1; break; }
            if (reaped == numeric) { errno = 0; continue; }
        }
        (*other_members)++;
        errno = 0;
    }
    if (errno != 0) result = -1;
    if (closedir(directory) != 0) result = -1;
    return result;
}
static int all_adopted_children_are_leader(pid_t child) {
    char path[96], bytes[4097];
    if (snprintf(path, sizeof(path), "/proc/self/task/%ld/children", (long)getpid()) >= (int)sizeof(path)) return -1;
    if (read_metadata(path, bytes, sizeof(bytes)) != 1) return -1;
    char *cursor = bytes;
    int count = 0;
    while (*cursor) {
        while (*cursor == ' ' || *cursor == '\n') cursor++;
        if (!*cursor) break;
        char *end;
        errno = 0;
        long numeric = strtol(cursor, &end, 10);
        if (errno || end == cursor || numeric != child || ++count > 1) return -1;
        cursor = end;
    }
    return count == 1 ? 0 : -1;
}
static bool settle_group(pid_t child, bool *leader_exited, int *status) {
    /* The leader is never reaped on this path. Even a zombie keeps its PID
     * reserved, so every signal belongs to this same owned session. */
    for (int stage = 0; stage < 2; stage++) {
        if (kill(-child, stage == 0 ? SIGTERM : SIGKILL) != 0 && errno != ESRCH) return false;
        long long begin = milliseconds();
        if (begin < 0) return false;
        long long deadline = begin + 2000;
        do {
            if (observe_leader(child, leader_exited, status) != 0) return false;
            int other_members;
            if (inspect_and_reap(child, *leader_exited, &other_members) != 0) return false;
            if (*leader_exited && other_members == 0 && all_adopted_children_are_leader(child) == 0) return true;
            pause_control();
            long long current = milliseconds();
            if (current < 0) return false;
            if (current >= deadline) break;
        } while (true);
    }
    return false;
}
int main(int argc, char **argv) {
    if (argc < 4 || argc > 66) { fputs("Invalid Cloak supervisor arguments.\n", stderr); return 125; }
    size_t argument_bytes = 0;
    for (int index = 1; index < argc; index++) {
        argument_bytes += strnlen(argv[index], 131073);
        if (argument_bytes > 131072) { fputs("Cloak supervisor arguments exceed limit.\n", stderr); return 125; }
    }
    int proof = open(argv[1], O_RDWR | O_CLOEXEC | O_NOFOLLOW);
    struct stat metadata;
    if (proof < 0 || fstat(proof, &metadata) != 0 || !S_ISREG(metadata.st_mode)
        || metadata.st_uid != getuid() || (metadata.st_mode & 0777) != 0600
        || metadata.st_nlink != 1 || metadata.st_size != 2 || read_control(proof) < 0) {
        fputs("Cloak supervisor proof file is invalid.\n", stderr);
        if (proof >= 0) close(proof);
        return 125;
    }
    if (read_control(proof) == 1) { write_state(proof, 'S'); close(proof); return 0; }
    if (prctl(PR_SET_DUMPABLE, 0) != 0 || prctl(PR_SET_CHILD_SUBREAPER, 1) != 0) {
        fputs("Cloak supervisor ownership setup failed.\n", stderr);
        if (write_state(proof, 'S') != 0) return 125;
        close(proof);
        return 125;
    }
    struct sigaction action = { .sa_handler = request_stop };
    sigemptyset(&action.sa_mask);
    struct sigaction reap = { .sa_handler = SIG_DFL };
    sigemptyset(&reap.sa_mask);
    struct sigaction ignored = { .sa_handler = SIG_IGN };
    sigemptyset(&ignored.sa_mask);
    if (sigaction(SIGTERM, &action, NULL) != 0 || sigaction(SIGINT, &action, NULL) != 0
        || sigaction(SIGCHLD, &reap, NULL) != 0 || sigaction(SIGPIPE, &ignored, NULL) != 0) { write_state(proof, 'S'); close(proof); return 125; }
    int established[2];
    if (pipe2(established, O_CLOEXEC) != 0) { write_state(proof, 'S'); close(proof); return 125; }
    int permission[2];
    if (pipe2(permission, O_CLOEXEC) != 0) { close(established[0]); close(established[1]); write_state(proof, 'S'); close(proof); return 125; }
    pid_t parent = getpid(), parent_owner = getppid();
    pid_t child = fork();
    if (child < 0) { write_state(proof, 'S'); close(proof); return 125; }
    if (child == 0) {
        close(established[0]);
        close(permission[1]);
        close(proof);
        struct sigaction normal = { .sa_handler = SIG_DFL };
        sigemptyset(&normal.sa_mask);
        if (sigaction(SIGTERM, &normal, NULL) != 0 || sigaction(SIGINT, &normal, NULL) != 0 || sigaction(SIGPIPE, &normal, NULL) != 0
            || prctl(PR_SET_DUMPABLE, 1) != 0 || getppid() != parent || setsid() != getpid()) _exit(125);
        if (write(established[1], "R", 1) != 1) _exit(125);
        close(established[1]);
        /* Reporting a session is not permission to execute. The parent must
         * confirm its ownership and publish readiness before any Node effect. */
        char grant;
        ssize_t granted;
        do { granted = read(permission[0], &grant, 1); } while (granted < 0 && errno == EINTR);
        close(permission[0]);
        if (granted != 1 || grant != 'G') _exit(125);
        execvp(argv[2], &argv[2]);
        _exit(125);
    }
    close(established[1]);
    close(permission[0]);
    char ready = 0;
    /* Child setup is synchronous and performs no external IO. Poll still
     * bounds accidental setup failure before credentials can be dispatched. */
    if (fcntl(established[0], F_SETFL, O_NONBLOCK) != 0) stop_requested = 1;
    long long setup_start = milliseconds();
    if (setup_start < 0) stop_requested = 1;
    long long setup_deadline = setup_start + 2000;
    while (!stop_requested) {
        long long current = milliseconds();
        if (current < 0 || current >= setup_deadline) break;
        ssize_t count = read(established[0], &ready, 1);
        if (count == 1 || count == 0) break;
        if (errno != EAGAIN && errno != EINTR) { stop_requested = 1; break; }
        pause_control();
    }
    close(established[0]);
    bool session_established = ready == 'R';
    if (session_established && (getpgid(child) != child || getsid(child) != child)) session_established = false;
    if (session_established && write_state(proof, 'R') == 0 && read_control(proof) == 0) {
        if (write(permission[1], "G", 1) != 1) stop_requested = 1;
    } else {
        session_established = false;
        stop_requested = 1;
    }
    close(permission[1]);
    close(STDIN_FILENO);
    close(STDOUT_FILENO);
    /* Node owns inherited stdout/stderr. EOF is not the supervisor proof. */
    bool exited = false;
    int status = 125;
    if (!session_established) {
        /* The withheld grant proves no exec/descendant effect occurred; signal
         * only our exact unreaped child, never an inherited parent group. */
        while (true) {
            if (kill(child, SIGKILL) != 0 && errno != ESRCH)
                fputs("Cloak bootstrap cleanup is unconfirmed; child identity remains held.\n", stderr);
            if (observe_leader(child, &exited, &status) == 0 && exited) break;
            pause_control();
        }
        if (waitpid(child, NULL, WNOHANG) != child) return 125;
        return publish_settled(proof, 125);
    }
    bool warned = false;
    while (true) {
        int control = read_control(proof);
        if (control < 0 || control == 1 || getppid() != parent_owner) stop_requested = 1;
        if (observe_leader(child, &exited, &status) != 0) stop_requested = 1;
        int other_members = -1;
        if (exited && inspect_and_reap(child, true, &other_members) != 0) stop_requested = 1;
        bool settled = exited && other_members == 0 && all_adopted_children_are_leader(child) == 0;
        if (!settled && (stop_requested || exited)) settled = settle_group(child, &exited, &status);
        if (settled) {
            if (waitpid(child, NULL, WNOHANG) != child) {
                fputs("Cloak supervisor settled processes but could not publish proof.\n", stderr);
                return 125;
            }
            return publish_settled(proof, status);
        }
        if (stop_requested && !warned) {
            fputs("Cloak supervisor settlement is unconfirmed; leader identity remains held.\n", stderr);
            warned = true;
        }
        pause_control();
    }
}
