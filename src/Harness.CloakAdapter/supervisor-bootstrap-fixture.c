#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <stdarg.h>

/* Inject failure at the parent's first readiness setup, after fork but before
 * permission to execute. This compiles the unchanged production lifecycle. */
static int fail_readiness_setup(int descriptor, int command, ...) {
    if (command == F_SETFL) { errno = EIO; return -1; }
    va_list arguments;
    va_start(arguments, command);
    int flags = va_arg(arguments, int);
    va_end(arguments);
    return fcntl(descriptor, command, flags);
}
#define fcntl fail_readiness_setup
#include "supervisor.c"
