// Canonical owned browser wire constants. Regenerate the managed projection with
// node scripts/generate-playwright-owner-protocol.mjs; --check verifies freshness.
#define HPO_EXEC 1
#define HPO_CLOSE 2
#define HPO_INSPECT 3
#define HPO_PAUSE 4
#define HPO_RESUME 5
#define HPO_COMPLETED 128
#define HPO_AUTHORITY 129
#define HPO_PAUSED 130
#define HPO_OWNED 1
#define HPO_FOREIGN 2
#define HPO_GONE 0
#define HPO_UNKNOWN 3
#define HPO_MAGIC 1213219378
#define HPO_COMPLETION_SUCCESS 200
#define HPO_COMPLETION_ERROR 201
#define HPO_REPLY_FIXED_BYTES 28
#define HPO_MANAGED_MODE "--playwright-owner"
#define HPO_MAINTENANCE_MODE "--playwright-maintenance"
#define HPO_MAX_ARGS 128
#define HPO_MAX_INPUT 262144
#define HPO_MAX_STDOUT 32768
#define HPO_MAX_STDERR 4096
