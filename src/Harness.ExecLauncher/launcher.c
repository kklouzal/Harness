#define _GNU_SOURCE

#include <errno.h>
#include <fcntl.h>
#include <linux/landlock.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/types.h>
#include <unistd.h>

#ifndef LANDLOCK_ACCESS_FS_REFER
#define LANDLOCK_ACCESS_FS_REFER (1ULL << 13)
#endif
#ifndef LANDLOCK_ACCESS_FS_TRUNCATE
#define LANDLOCK_ACCESS_FS_TRUNCATE (1ULL << 14)
#endif
#ifndef LANDLOCK_ACCESS_FS_IOCTL_DEV
#define LANDLOCK_ACCESS_FS_IOCTL_DEV (1ULL << 15)
#endif
#ifndef LANDLOCK_SCOPE_SIGNAL
#define LANDLOCK_SCOPE_SIGNAL (1ULL << 1)
#endif

struct harness_ruleset_attr {
    uint64_t handled_access_fs;
    uint64_t handled_access_net;
    uint64_t scoped;
};

struct harness_path_beneath_attr {
    uint64_t allowed_access;
    int32_t parent_fd;
    uint32_t reserved;
};

static void fail(const char *operation)
{
    fprintf(stderr, "Harness execution sandbox failed: %s (errno %d).\n", operation, errno);
    exit(125);
}

static int create_ruleset(const void *attribute, size_t size, uint32_t flags)
{
    return (int)syscall(SYS_landlock_create_ruleset, attribute, size, flags);
}

static void add_path_rule(int ruleset, const char *path, uint64_t access)
{
    int parent = open(path, O_PATH | O_CLOEXEC);
    if (parent < 0)
        fail("could not open an allowed path");

    struct harness_path_beneath_attr attribute = {
        .allowed_access = access,
        .parent_fd = parent,
        .reserved = 0
    };
    if (syscall(SYS_landlock_add_rule, ruleset, LANDLOCK_RULE_PATH_BENEATH, &attribute, 0) != 0) {
        close(parent);
        fail("could not add an allowed path");
    }
    close(parent);
}

int main(int argc, char **argv)
{
    if (argc != 3) {
        errno = EINVAL;
        fail("invalid invocation");
    }

    char workspace[4096];
    if (realpath(argv[1], workspace) == NULL)
        fail("workspace is unavailable");
    const char *prefix = "/workspaces/";
    if (strncmp(workspace, prefix, strlen(prefix)) != 0 || workspace[strlen(prefix)] == '\0') {
        errno = EPERM;
        fail("workspace is outside the execution root");
    }
    if (chdir(workspace) != 0)
        fail("could not enter workspace");

    int abi = create_ruleset(NULL, 0, LANDLOCK_CREATE_RULESET_VERSION);
    if (abi < 1)
        fail("Landlock is unavailable");

    uint64_t handled = LANDLOCK_ACCESS_FS_EXECUTE |
        LANDLOCK_ACCESS_FS_WRITE_FILE | LANDLOCK_ACCESS_FS_READ_FILE |
        LANDLOCK_ACCESS_FS_READ_DIR | LANDLOCK_ACCESS_FS_REMOVE_DIR |
        LANDLOCK_ACCESS_FS_REMOVE_FILE | LANDLOCK_ACCESS_FS_MAKE_CHAR |
        LANDLOCK_ACCESS_FS_MAKE_DIR | LANDLOCK_ACCESS_FS_MAKE_REG |
        LANDLOCK_ACCESS_FS_MAKE_SOCK | LANDLOCK_ACCESS_FS_MAKE_FIFO |
        LANDLOCK_ACCESS_FS_MAKE_BLOCK | LANDLOCK_ACCESS_FS_MAKE_SYM;
    if (abi >= 2)
        handled |= LANDLOCK_ACCESS_FS_REFER;
    if (abi >= 3)
        handled |= LANDLOCK_ACCESS_FS_TRUNCATE;
    if (abi >= 5)
        handled |= LANDLOCK_ACCESS_FS_IOCTL_DEV;

    struct harness_ruleset_attr ruleset_attribute = {
        .handled_access_fs = handled,
        .handled_access_net = 0,
        .scoped = abi >= 6 ? LANDLOCK_SCOPE_SIGNAL : 0
    };
    size_t attribute_size = abi >= 6 ? sizeof(ruleset_attribute) : sizeof(uint64_t);
    int ruleset = create_ruleset(&ruleset_attribute, attribute_size, 0);
    if (ruleset < 0)
        fail("could not create Landlock ruleset");

    const uint64_t read_only = LANDLOCK_ACCESS_FS_READ_FILE | LANDLOCK_ACCESS_FS_READ_DIR;
    const uint64_t read_execute = read_only | LANDLOCK_ACCESS_FS_EXECUTE;
    add_path_rule(ruleset, workspace, handled);

    const char *executable_system[] = {
        "/usr", "/opt", "/bin", "/sbin", "/lib", "/lib64"
    };
    for (size_t index = 0; index < sizeof(executable_system) / sizeof(executable_system[0]); index++) {
        if (faccessat(AT_FDCWD, executable_system[index], F_OK, AT_EACCESS) == 0)
            add_path_rule(ruleset, executable_system[index], read_execute & handled);
    }
    const char *readable_system[] = { "/etc", "/var", "/tmp" };
    for (size_t index = 0; index < sizeof(readable_system) / sizeof(readable_system[0]); index++) {
        if (faccessat(AT_FDCWD, readable_system[index], F_OK, AT_EACCESS) == 0)
            add_path_rule(ruleset, readable_system[index], read_only & handled);
    }
    const char *kernel_metadata[] = { "/proc", "/sys" };
    for (size_t index = 0; index < sizeof(kernel_metadata) / sizeof(kernel_metadata[0]); index++) {
        if (faccessat(AT_FDCWD, kernel_metadata[index], F_OK, AT_EACCESS) == 0)
            add_path_rule(ruleset, kernel_metadata[index], read_only & handled);
    }
    const char *devices[] = { "/dev/null", "/dev/zero", "/dev/random", "/dev/urandom" };
    uint64_t device_access = (LANDLOCK_ACCESS_FS_READ_FILE |
        LANDLOCK_ACCESS_FS_WRITE_FILE | LANDLOCK_ACCESS_FS_IOCTL_DEV) & handled;
    for (size_t index = 0; index < sizeof(devices) / sizeof(devices[0]); index++) {
        if (faccessat(AT_FDCWD, devices[index], F_OK, AT_EACCESS) == 0)
            add_path_rule(ruleset, devices[index], device_access);
    }

    if (prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) != 0)
        fail("could not set no-new-privileges");
    if (syscall(SYS_landlock_restrict_self, ruleset, 0) != 0)
        fail("could not enter Landlock ruleset");
    close(ruleset);

    umask(002);
    if (setsid() < 0)
        fail("could not create command process group");
    char *const command[] = {
        "/bin/bash",
        "--noprofile",
        "--norc",
        "-c",
        argv[2],
        NULL
    };
    execv("/bin/bash", command);
    fail("could not execute command shell");
    return 125;
}
