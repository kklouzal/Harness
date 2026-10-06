#include <stddef.h>
#include <sys/stat.h>
#include <linux/stat.h>

/* Independent target-header oracle for WorkspaceFileSystem's statx projection. */
_Static_assert(sizeof(struct statx) == 256, "statx buffer contract changed");
_Static_assert(offsetof(struct statx, stx_mask) == 0, "statx mask offset changed");
_Static_assert(offsetof(struct statx, stx_mode) == 28, "statx mode offset changed");
_Static_assert(STATX_TYPE == 1, "statx type mask changed");
_Static_assert(S_IFMT == 0xf000, "file type mask changed");
_Static_assert(S_IFREG == 0x8000, "regular file type changed");

int main(void) { return 0; }
