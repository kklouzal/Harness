// Protocol v2: private runtime-owned pipes, never child stdout. All integers are
// unsigned network byte order except the completed command's signed exit code.
// Input: kind:u8, length:u32; EXEC payload=id:u64,argc:u32,[length:u32,UTF8]*.
// CLOSE has no payload. Output starts with "HPB2", then COMPLETED frames with
// id:u64,exit:i32,stdout_overflow:u32,stderr_overflow:u32,outlen:u32,receipt:u32,
// followed by the bounded stdout/stderr bytes. The protected proof, not these
// frames or a CLI acknowledgement, establishes whole-session settlement.
// INSPECT payload=id:u64,pid:u32,start_ticks:u64; AUTHORITY response=id:u64,
// state:u8. Only a currently pinned direct adopted child can be OWNED.
// PAUSE and RESUME have no payload; PAUSED response=stopped:u8, the state that
// now holds. EXEC, CLOSE and the end of input continue a stopped tree first.
#include <sys/signalfd.h>
#include "playwright-owner-protocol.h"

static uint32_t hpo_u32(const unsigned char *bytes)
{
    uint32_t value;
    memcpy(&value, bytes, sizeof(value));
    return ntohl(value);
}

static uint64_t hpo_u64(const unsigned char *bytes)
{
    uint64_t value = 0;
    for (size_t index = 0; index < 8; index++) value = (value << 8) | bytes[index];
    return value;
}

static void hpo_put32(unsigned char *bytes, uint32_t value)
{
    value = htonl(value);
    memcpy(bytes, &value, sizeof(value));
}

static void hpo_put64(unsigned char *bytes, uint64_t value)
{
    for (int index = 7; index >= 0; index--) { bytes[index] = (unsigned char)value; value >>= 8; }
}

static int hpo_write(const void *bytes, size_t length)
{
    const unsigned char *next = bytes;
    while (length > 0) {
        ssize_t count = write(STDOUT_FILENO, next, length);
        if (count < 0 && errno == EINTR) continue;
        if (count <= 0) return -1;
        next += count;
        length -= (size_t)count;
    }
    return 0;
}

static int hpo_read_output(int *descriptor, unsigned char *retained, size_t maximum,
    size_t *length, int *overflow)
{
    unsigned char buffer[8192];
    ssize_t count = read(*descriptor, buffer, sizeof(buffer));
    if (count == 0) { close(*descriptor); *descriptor = -1; return 0; }
    if (count < 0) return errno == EINTR || errno == EAGAIN || errno == EWOULDBLOCK ? 0 : -1;
    size_t keep = (size_t)count < maximum - *length ? (size_t)count : maximum - *length;
    if (keep > 0) memcpy(retained + *length, buffer, keep);
    *length += keep;
    *overflow |= keep != (size_t)count;
    return 0;
}

static int hpo_complete(uint64_t id, int status, unsigned char *output, size_t output_length,
    unsigned char *diagnostics, size_t diagnostics_length, int output_overflow, int diagnostics_overflow)
{
    unsigned char header[5 + HPO_REPLY_FIXED_BYTES];
    int raw_exit = command_exit_code(status);
    int receipt = WIFEXITED(status)
        && (raw_exit == HPO_COMPLETION_SUCCESS || raw_exit == HPO_COMPLETION_ERROR);
    int semantic_exit = receipt ? raw_exit == HPO_COMPLETION_SUCCESS ? 0 : 1 : raw_exit;
    header[0] = HPO_COMPLETED;
    hpo_put32(header + 1, (uint32_t)(HPO_REPLY_FIXED_BYTES + output_length + diagnostics_length));
    hpo_put64(header + 5, id);
    hpo_put32(header + 13, (uint32_t)semantic_exit);
    hpo_put32(header + 17, (uint32_t)output_overflow);
    hpo_put32(header + 21, (uint32_t)diagnostics_overflow);
    hpo_put32(header + 25, (uint32_t)output_length);
    hpo_put32(header + 29, (uint32_t)receipt);
    // The stderr length is derivable from the frame length and stdout length.
    // Keep the fixed payload bounded and independent of retained output.
    return hpo_write(header, sizeof(header)) == 0
        && hpo_write(output, output_length) == 0
        && hpo_write(diagnostics, diagnostics_length) == 0 ? 0 : -1;
}

static int hpo_identity(pid_t pid, pid_t *parent, uint64_t *started)
{
    char path[64];
    if (snprintf(path, sizeof(path), "/proc/%ld/stat", (long)pid) >= (int)sizeof(path)) return -1;
    FILE *file = fopen(path, "r");
    if (file == NULL) return -1;
    char bytes[4096];
    char *line = fgets(bytes, sizeof(bytes), file);
    int failed = ferror(file);
    fclose(file);
    if (line == NULL || failed) return -1;
    char *end = strrchr(bytes, ')');
    if (end == NULL) return -1;
    char *state = NULL;
    char *part = strtok_r(end + 1, " \t\r\n", &state);
    for (int field = 3; part != NULL; field++, part = strtok_r(NULL, " \t\r\n", &state)) {
        if (field == 4 || field == 22) {
            if (*part < '0' || *part > '9') return -1;
            errno = 0;
            char *tail;
            unsigned long long value = strtoull(part, &tail, 10);
            if (errno != 0 || *tail != '\0') return -1;
            if (field == 4) {
                if (value > INT32_MAX) return -1;
                *parent = (pid_t)value;
            } else {
                *started = (uint64_t)value;
                return 0;
            }
        }
    }
    return -1;
}

static unsigned char hpo_authority(pid_t pid, uint64_t expected_start)
{
    int process = (int)syscall(SYS_pidfd_open, pid, 0);
    if (process < 0) return errno == ESRCH ? HPO_GONE : HPO_UNKNOWN;
    pid_t parent = -1;
    uint64_t started = 0;
    int inspected = hpo_identity(pid, &parent, &started);
    int alive = (int)syscall(SYS_pidfd_send_signal, process, 0, NULL, 0);
    int error = errno;
    int closed = close(process);
    if (closed != 0) return HPO_UNKNOWN;
    if (alive != 0) return error == ESRCH ? HPO_GONE : HPO_UNKNOWN;
    if (inspected != 0) return HPO_UNKNOWN;
    // The pinned CLI spawns the daemon directly. Its CLI has exited before a
    // completion frame, so the daemon is now adopted by this actual subreaper.
    return parent == getpid() && started == expected_start ? HPO_OWNED : HPO_FOREIGN;
}

static int hpo_decode(unsigned char *payload, uint32_t length, uint64_t previous_id,
    const char *session_argument, uint64_t *id, char *arguments[HPO_MAX_ARGS + 2])
{
    if (length < 12) return -1;
    *id = hpo_u64(payload);
    uint32_t count = hpo_u32(payload + 8);
    if (*id == 0 || *id <= previous_id || count < 3 || count > HPO_MAX_ARGS) return -1;
    size_t read_offset = 12;
    size_t write_offset = 0;
    arguments[0] = (char *)PLAYWRIGHT_EXECUTABLE;
    for (uint32_t index = 0; index < count; index++) {
        if (length - read_offset < 4) return -1;
        uint32_t size = hpo_u32(payload + read_offset);
        read_offset += 4;
        if (size > length - read_offset || memchr(payload + read_offset, '\0', size) != NULL) return -1;
        arguments[index + 1] = (char *)payload + write_offset;
        memmove(payload + write_offset, payload + read_offset, size);
        payload[write_offset + size] = '\0';
        write_offset += (size_t)size + 1;
        read_offset += size;
    }
    arguments[count + 1] = NULL;
    return read_offset == length && strcmp(arguments[1], "--json") == 0
        && strcmp(arguments[2], session_argument) == 0 ? 0 : -1;
}

static pid_t hpo_start(const char *workspace, char **arguments, int signals, int *output, int *diagnostics)
{
    int pipes[2][2];
    if (pipe2(pipes[0], O_CLOEXEC) != 0) return -1;
    if (pipe2(pipes[1], O_CLOEXEC) != 0) { close(pipes[0][0]); close(pipes[0][1]); return -1; }
    if (fcntl(pipes[0][0], F_SETFL, O_NONBLOCK) != 0 || fcntl(pipes[1][0], F_SETFL, O_NONBLOCK) != 0) {
        close(pipes[0][0]); close(pipes[0][1]); close(pipes[1][0]); close(pipes[1][1]);
        return -1;
    }
    pid_t child = fork();
    if (child == 0) {
        if (proof_fd >= 0) close(proof_fd);
        proof_fd = -1;
        cleanup_child = -1;
        close(signals);
        close(pipes[0][0]); close(pipes[1][0]);
        int input = open("/dev/null", O_RDONLY | O_CLOEXEC);
        if (input < 0 || dup2(input, STDIN_FILENO) < 0
            || dup2(pipes[0][1], STDOUT_FILENO) < 0 || dup2(pipes[1][1], STDERR_FILENO) < 0) _exit(125);
        if (input > STDERR_FILENO) close(input);
        close(pipes[0][1]); close(pipes[1][1]);
        sigset_t mask;
        if (sigprocmask(SIG_SETMASK, NULL, &mask) != 0) _exit(125);
        sigdelset(&mask, SIGCHLD);
        restore_child_shutdown_signals(&mask);
        apply_landlock(workspace);
        if (setsid() < 0) _exit(125);
        if (setenv("HARNESS_PLAYWRIGHT_OWNED_CLI", "1", 1) != 0) _exit(125);
        execv(PLAYWRIGHT_EXECUTABLE, arguments);
        _exit(125);
    }
    close(pipes[0][1]); close(pipes[1][1]);
    if (child < 0) { close(pipes[0][0]); close(pipes[1][0]); return -1; }
    *output = pipes[0][0]; *diagnostics = pipes[1][0];
    return child;
}

struct hpo_process { pid_t pid; pid_t parent; char state; int owned; };

// Every live descendant of this owner, from one /proc pass. The kernel reparents
// orphans to this subreaper, so the parent links always lead back to it.
static int hpo_descendants(struct hpo_process *table, size_t capacity, size_t *found)
{
    DIR *directory = opendir("/proc");
    if (directory == NULL) return -1;
    size_t count = 0;
    int failed = 0;
    while (!failed) {
        errno = 0;
        struct dirent *entry = readdir(directory);
        if (entry == NULL) { failed = errno != 0; break; }
        char *end = NULL;
        long value = strtol(entry->d_name, &end, 10);
        if (end == entry->d_name || *end != '\0' || value <= 0 || value > INT32_MAX) continue;
        struct hpo_process item = { .pid = (pid_t)value };
        int inspected = process_info(item.pid, &item.parent, &item.state);
        if (inspected == 0 || (inspected > 0 && item.state == 'Z')) continue;
        if (inspected < 0 || count == capacity) { failed = 1; break; }
        table[count++] = item;
    }
    closedir(directory);
    if (failed) return -1;
    pid_t owner = getpid();
    size_t owned = 0;
    for (int changed = 1; changed;) {
        changed = 0;
        for (size_t index = 0; index < count; index++) {
            if (table[index].owned) continue;
            int descends = table[index].parent == owner;
            for (size_t parent = 0; !descends && parent < count; parent++)
                descends = table[parent].owned && table[parent].pid == table[index].parent;
            if (descends) { table[index].owned = 1; owned++; changed = 1; }
        }
    }
    size_t kept = 0;
    for (size_t index = 0; index < count; index++) if (table[index].owned) table[kept++] = table[index];
    *found = owned;
    return 0;
}

// The pinned handle is checked against the listed parent before delivery, so a
// recycled PID outside this tree is never stopped. An orphan is this owner's own.
static int hpo_signal_descendant(const struct hpo_process *item, int signal_number)
{
    int process = (int)syscall(SYS_pidfd_open, item->pid, 0);
    if (process < 0) return errno == ESRCH ? 0 : -1;
    pid_t parent;
    char state;
    int inspected = process_info(item->pid, &parent, &state);
    int result = inspected < 0 ? -1 : 0;
    if (inspected > 0 && (parent == item->parent || parent == getpid())
        && syscall(SYS_pidfd_send_signal, process, signal_number, NULL, 0) != 0 && errno != ESRCH) result = -1;
    close(process);
    return result;
}

// Repeats until one pass finds the whole tree in the wanted state: a process may
// fork between the listing and its own stop, and a stop is not immediate.
// Continuing signals every process once, also one that still runs: a process that
// waits for its disk takes a stop only later, and SIGCONT discards that stop.
// It also retries a failed pass, because a tree left stopped would hang its user.
static int hpo_set_paused(int paused)
{
    static struct hpo_process table[8192];
    const struct timespec delay = { .tv_sec = 0, .tv_nsec = 5000000L };
    int signal_all = !paused;
    for (int attempt = 0; attempt < 100; attempt++) {
        size_t count = 0, pending = 0;
        int failed = hpo_descendants(table, sizeof(table) / sizeof(table[0]), &count) != 0;
        for (size_t index = 0; index < count; index++) {
            if (!signal_all && (table[index].state == 'T') == paused) continue;
            pending++;
            failed |= hpo_signal_descendant(&table[index], paused ? SIGSTOP : SIGCONT) != 0;
        }
        if (failed && paused) return -1;
        if (!failed && pending == 0) return 0;
        signal_all &= failed;
        nanosleep(&delay, NULL);
    }
    return -1;
}

static int hpo_reply_paused(int paused)
{
    unsigned char reply[6];
    reply[0] = HPO_PAUSED;
    hpo_put32(reply + 1, 1);
    reply[5] = (unsigned char)paused;
    return hpo_write(reply, sizeof(reply));
}

static int hpo_settle_children(void)
{
    const struct timespec delay = { .tv_sec = 0, .tv_nsec = SESSION_SHUTDOWN_DELAY_NANOSECONDS };
    pid_t owner = getpid();
    for (int attempt = 0; attempt < 2 * SESSION_SHUTDOWN_ATTEMPTS; attempt++) {
        if (reap_owned_children_now() > 0) return 1;
        // As direct children exit, the subreaper adopts their remaining
        // descendants. Each pass signals only current children using pinned
        // process identities. A failed scan cannot supply proof or end the
        // retry while this supervisor still owns the tree.
        int signal_number = attempt < SESSION_SHUTDOWN_ATTEMPTS ? SIGTERM : SIGKILL;
        (void)signal_children(owner, signal_number);
        nanosleep(&delay, NULL);
    }
    return reap_owned_children();
}

static int run_playwright_owner(const char *workspace, const char *session_argument, int maintenance)
{
    protect_supervisor();
    if (prctl(PR_SET_CHILD_SUBREAPER, 1, 0, 0, 0) != 0) fail("could not configure browser descendant owner");
    install_shutdown_handlers();
    signal(SIGPIPE, SIG_IGN);
    sigset_t mask;
    sigemptyset(&mask);
    sigaddset(&mask, SIGCHLD);
    if (sigprocmask(SIG_BLOCK, &mask, NULL) != 0) fail("could not block browser child notification");
    int signals = signalfd(-1, &mask, SFD_CLOEXEC | SFD_NONBLOCK);
    if (signals < 0) fail("could not create browser child notification");
    unsigned char payload[HPO_MAX_INPUT + 1];
    unsigned char output[HPO_MAX_STDOUT];
    unsigned char diagnostics[HPO_MAX_STDERR];
    char *arguments[HPO_MAX_ARGS + 2];
    uint64_t previous_id = 0;
    uint64_t id = 0;
    size_t output_length = 0, diagnostics_length = 0;
    int output_overflow = 0, diagnostics_overflow = 0;
    pid_t child = -1;
    int output_fd = -1, diagnostics_fd = -1;
    unsigned char hello[4];
    hpo_put32(hello, HPO_MAGIC);
    int failed = hpo_write(hello, sizeof(hello)) != 0;
    int closing = failed;
    int action_unconfirmed = 0;
    int paused = 0;
    while (!closing && !stop_requested) {
        if (child > 0) {
            siginfo_t observed = { 0 };
            if (waitid(P_PID, (id_t)child, &observed, WEXITED | WNOHANG | WNOWAIT | __WALL) != 0) { failed = 1; break; }
            if (observed.si_pid == child && output_fd < 0 && diagnostics_fd < 0) {
                int status;
                if (waitpid(child, &status, 0) != child) { failed = 1; break; }
                child = -1;
                int result = command_exit_code(status);
                action_unconfirmed = !WIFEXITED(status)
                    || (result != HPO_COMPLETION_SUCCESS && result != HPO_COMPLETION_ERROR);
                if (hpo_complete(id, status, output, output_length, diagnostics, diagnostics_length,
                        output_overflow, diagnostics_overflow) != 0) { failed = 1; break; }
            }
        }
        if (child < 0) {
            int status;
            while (waitpid(-1, &status, WNOHANG | __WALL) > 0) { }
        }
        struct pollfd descriptors[4] = {
            { .fd = STDIN_FILENO, .events = POLLIN },
            { .fd = output_fd, .events = POLLIN },
            { .fd = diagnostics_fd, .events = POLLIN },
            { .fd = signals, .events = POLLIN }
        };
        int polled = poll(descriptors, 4, -1);
        if (polled < 0) { if (errno == EINTR) continue; failed = 1; break; }
        if (descriptors[0].revents & (POLLIN | POLLHUP | POLLERR)) {
            unsigned char header[5];
            ssize_t received = read_exact(STDIN_FILENO, header, sizeof(header));
            if (received == 0) break;
            if (received != (ssize_t)sizeof(header)) { failed = 1; break; }
            uint32_t length = hpo_u32(header + 1);
            if (header[0] == HPO_CLOSE && length == 0) break;
            if (!maintenance && (header[0] == HPO_PAUSE || header[0] == HPO_RESUME) && length == 0) {
                if (header[0] == HPO_PAUSE && !paused && child < 0 && !action_unconfirmed) {
                    paused = hpo_set_paused(1) == 0;
                    // A partly stopped tree is no usable state: let all of it run.
                    if (!paused && hpo_set_paused(0) != 0) { failed = 1; break; }
                } else if (header[0] == HPO_RESUME && paused) {
                    if (hpo_set_paused(0) != 0) { failed = 1; break; }
                    paused = 0;
                }
                if (hpo_reply_paused(paused) != 0) { failed = 1; break; }
                continue;
            }
            if (!maintenance && header[0] == HPO_INSPECT && length == 20 && child < 0) {
                if (read_exact(STDIN_FILENO, payload, length) != (ssize_t)length) { failed = 1; break; }
                uint64_t inspected_id = hpo_u64(payload);
                uint32_t pid = hpo_u32(payload + 8);
                if (inspected_id == 0 || inspected_id <= previous_id || pid == 0 || pid > INT32_MAX) { failed = 1; break; }
                previous_id = inspected_id;
                unsigned char reply[14];
                reply[0] = HPO_AUTHORITY;
                hpo_put32(reply + 1, 9);
                hpo_put64(reply + 5, inspected_id);
                reply[13] = hpo_authority((pid_t)pid, hpo_u64(payload + 12));
                if (hpo_write(reply, sizeof(reply)) != 0) { failed = 1; break; }
                continue;
            }
            if (header[0] != HPO_EXEC || length > HPO_MAX_INPUT || child > 0 || action_unconfirmed
                || read_exact(STDIN_FILENO, payload, length) != (ssize_t)length
                || hpo_decode(payload, length, previous_id, session_argument, &id, arguments) != 0) { failed = 1; break; }
            if (maintenance && (arguments[4] != NULL || strcmp(arguments[3], "close") != 0)) { failed = 1; break; }
            if (paused) {
                if (hpo_set_paused(0) != 0) { failed = 1; break; }
                paused = 0;
            }
            previous_id = id;
            output_length = diagnostics_length = 0;
            output_overflow = diagnostics_overflow = 0;
            child = hpo_start(workspace, arguments, signals, &output_fd, &diagnostics_fd);
            if (child < 0) { failed = 1; break; }
        }
        if (output_fd >= 0 && descriptors[1].revents & (POLLIN | POLLHUP | POLLERR)
            && hpo_read_output(&output_fd, output, sizeof(output), &output_length, &output_overflow) != 0) { failed = 1; break; }
        if (diagnostics_fd >= 0 && descriptors[2].revents & (POLLIN | POLLHUP | POLLERR)
            && hpo_read_output(&diagnostics_fd, diagnostics, sizeof(diagnostics), &diagnostics_length, &diagnostics_overflow) != 0) { failed = 1; break; }
        if (descriptors[3].revents & POLLIN) {
            struct signalfd_siginfo notification;
            while (read(signals, &notification, sizeof(notification)) == (ssize_t)sizeof(notification)) { }
        }
    }
    // A stopped process would leave its SIGTERM pending until it is killed.
    if (paused) (void)hpo_set_paused(0);
    // Only this owner can acknowledge its complete tree, including detached
    // daemons/Chromium and children adopted after an earlier CLI process exited.
    int settled = hpo_settle_children();
    if (!settled) fprintf(stderr, "Browser owner could not confirm that every adopted child was reaped.\n");
    write_process_proof(settled);
    if (output_fd >= 0) close(output_fd);
    if (diagnostics_fd >= 0) close(diagnostics_fd);
    close(signals);
    return failed || !settled ? 125 : 0;
}
