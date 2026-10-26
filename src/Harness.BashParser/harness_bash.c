// Minimal shim over tree-sitter core and tree-sitter-bash for the server's
// shell deny-rule analysis. Built by scripts/build-bash-parser together with
// the pinned upstream sources into libharness_bash.so.
//
// Contract (all functions are reentrant; the shim keeps no mutable globals):
// - harness_bash_parse copies the complete syntax tree into one flat,
//   preorder node array owned by the returned tree handle and releases the
//   tree-sitter parser and tree before returning. The caller must release the
//   handle exactly once with harness_bash_tree_free.
// - Source length, node count and wall time are bounded by the caller's
//   arguments and by HARNESS_BASH_MAX_SOURCE_BYTES/HARNESS_BASH_MAX_NODES.
//   A parse that exceeds a bound returns a status and no tree.
// - Node ranges are UTF-8 byte offsets into the caller's buffer.
// - tree-sitter's default allocator aborts the process on allocation failure;
//   the source and node bounds keep the parse's memory proportional to its
//   bounded input. Shim allocations report HARNESS_BASH_OUT_OF_MEMORY.
#include <stdbool.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#include "tree_sitter/api.h"

#define HARNESS_BASH_EXPORT __attribute__((visibility("default")))

// Incremented on any change to the node layout, status values or signatures.
#define HARNESS_BASH_ABI_VERSION 1
#define HARNESS_BASH_MAX_SOURCE_BYTES (4u * 1024u * 1024u)
#define HARNESS_BASH_MAX_NODES (1u << 22)
#define HARNESS_BASH_NO_PARENT UINT32_MAX
#define HARNESS_BASH_ERROR_SYMBOL 0xFFFFu

enum
{
    HARNESS_BASH_OK = 0,
    HARNESS_BASH_INVALID_ARGUMENT = 1,
    HARNESS_BASH_SOURCE_TOO_LARGE = 2,
    HARNESS_BASH_TIMED_OUT = 3,
    HARNESS_BASH_NODE_LIMIT = 4,
    HARNESS_BASH_OUT_OF_MEMORY = 5,
    HARNESS_BASH_PARSER_FAILURE = 6,
};

enum
{
    HARNESS_BASH_NODE_NAMED = 1,
    HARNESS_BASH_NODE_ERROR = 2,
    HARNESS_BASH_NODE_MISSING = 4,
    HARNESS_BASH_NODE_EXTRA = 8,
};

// 20 bytes, naturally aligned; mirrored by BashParserNative.Node in the server.
typedef struct
{
    uint32_t parent;
    uint32_t start_byte;
    uint32_t end_byte;
    uint16_t symbol;
    uint16_t field;
    uint8_t flags;
    uint8_t reserved[3];
} harness_bash_node;

typedef struct
{
    uint32_t count;
    harness_bash_node *nodes;
} harness_bash_tree;

const TSLanguage *tree_sitter_bash(void);

typedef struct
{
    struct timespec deadline;
} parse_deadline;

static bool deadline_passed(TSParseState *state)
{
    const parse_deadline *deadline = state->payload;
    struct timespec now;
    if (clock_gettime(CLOCK_MONOTONIC, &now) != 0) return true;
    return now.tv_sec > deadline->deadline.tv_sec
        || (now.tv_sec == deadline->deadline.tv_sec && now.tv_nsec >= deadline->deadline.tv_nsec);
}

static bool make_deadline(uint64_t timeout_micros, parse_deadline *deadline)
{
    if (clock_gettime(CLOCK_MONOTONIC, &deadline->deadline) != 0) return false;
    uint64_t seconds = timeout_micros / 1000000u;
    uint64_t nanos = (uint64_t)deadline->deadline.tv_nsec + (timeout_micros % 1000000u) * 1000u;
    deadline->deadline.tv_sec += (time_t)(seconds + nanos / 1000000000u);
    deadline->deadline.tv_nsec = (long)(nanos % 1000000000u);
    return true;
}

typedef struct
{
    const char *text;
    uint32_t length;
} source_buffer;

static const char *read_source(void *payload, uint32_t byte_index, TSPoint position, uint32_t *bytes_read)
{
    (void)position;
    const source_buffer *buffer = payload;
    if (byte_index >= buffer->length)
    {
        *bytes_read = 0;
        return "";
    }
    *bytes_read = buffer->length - byte_index;
    return buffer->text + byte_index;
}

static int copy_tree(TSNode root, uint32_t max_nodes, harness_bash_tree *tree)
{
    uint32_t capacity = 256;
    uint32_t depth_capacity = 64;
    uint32_t depth = 0;
    harness_bash_node *nodes = malloc(sizeof(*nodes) * capacity);
    uint32_t *parents = malloc(sizeof(*parents) * depth_capacity);
    if (nodes == NULL || parents == NULL)
    {
        free(nodes);
        free(parents);
        return HARNESS_BASH_OUT_OF_MEMORY;
    }

    TSTreeCursor cursor = ts_tree_cursor_new(root);
    uint32_t count = 0;
    int status = HARNESS_BASH_OK;
    for (;;)
    {
        if (count == max_nodes)
        {
            status = HARNESS_BASH_NODE_LIMIT;
            break;
        }
        if (count == capacity)
        {
            uint32_t next = capacity > max_nodes / 2 ? max_nodes : capacity * 2;
            harness_bash_node *grown = realloc(nodes, sizeof(*nodes) * next);
            if (grown == NULL)
            {
                status = HARNESS_BASH_OUT_OF_MEMORY;
                break;
            }
            nodes = grown;
            capacity = next;
        }

        TSNode node = ts_tree_cursor_current_node(&cursor);
        harness_bash_node *copy = &nodes[count];
        memset(copy, 0, sizeof(*copy));
        copy->parent = depth == 0 ? HARNESS_BASH_NO_PARENT : parents[depth - 1];
        copy->start_byte = ts_node_start_byte(node);
        copy->end_byte = ts_node_end_byte(node);
        copy->symbol = ts_node_symbol(node);
        copy->field = ts_tree_cursor_current_field_id(&cursor);
        copy->flags = (uint8_t)((ts_node_is_named(node) ? HARNESS_BASH_NODE_NAMED : 0)
            | (ts_node_is_error(node) ? HARNESS_BASH_NODE_ERROR : 0)
            | (ts_node_is_missing(node) ? HARNESS_BASH_NODE_MISSING : 0)
            | (ts_node_is_extra(node) ? HARNESS_BASH_NODE_EXTRA : 0));
        uint32_t index = count++;

        if (ts_tree_cursor_goto_first_child(&cursor))
        {
            if (depth == depth_capacity)
            {
                uint32_t *grown = realloc(parents, sizeof(*parents) * depth_capacity * 2);
                if (grown == NULL)
                {
                    status = HARNESS_BASH_OUT_OF_MEMORY;
                    break;
                }
                parents = grown;
                depth_capacity *= 2;
            }
            parents[depth++] = index;
            continue;
        }
        bool advanced = false;
        while (!advanced)
        {
            if (ts_tree_cursor_goto_next_sibling(&cursor))
            {
                advanced = true;
            }
            else if (depth > 0 && ts_tree_cursor_goto_parent(&cursor))
            {
                depth--;
            }
            else
            {
                break;
            }
        }
        if (!advanced) break;
    }
    ts_tree_cursor_delete(&cursor);
    free(parents);
    if (status != HARNESS_BASH_OK)
    {
        free(nodes);
        return status;
    }
    tree->count = count;
    tree->nodes = nodes;
    return HARNESS_BASH_OK;
}

HARNESS_BASH_EXPORT int32_t harness_bash_abi_version(void)
{
    return HARNESS_BASH_ABI_VERSION;
}

HARNESS_BASH_EXPORT uint32_t harness_bash_max_source_bytes(void)
{
    return HARNESS_BASH_MAX_SOURCE_BYTES;
}

HARNESS_BASH_EXPORT uint32_t harness_bash_symbol_count(void)
{
    return ts_language_symbol_count(tree_sitter_bash());
}

// Returns a static string owned by the language, or NULL when out of range.
// Error nodes carry tree-sitter's reserved symbol 0xFFFF, named "ERROR".
HARNESS_BASH_EXPORT const char *harness_bash_symbol_name(uint32_t symbol)
{
    const TSLanguage *language = tree_sitter_bash();
    if (symbol != HARNESS_BASH_ERROR_SYMBOL && symbol >= ts_language_symbol_count(language)) return NULL;
    return ts_language_symbol_name(language, (TSSymbol)symbol);
}

HARNESS_BASH_EXPORT uint32_t harness_bash_field_count(void)
{
    return ts_language_field_count(tree_sitter_bash());
}

// Field 0 means "no field" and returns NULL, as do out-of-range IDs.
HARNESS_BASH_EXPORT const char *harness_bash_field_name(uint32_t field)
{
    const TSLanguage *language = tree_sitter_bash();
    if (field == 0 || field > ts_language_field_count(language)) return NULL;
    return ts_language_field_name_for_id(language, (TSFieldId)field);
}

HARNESS_BASH_EXPORT int32_t harness_bash_parse(
    const uint8_t *source,
    uint32_t length,
    uint64_t timeout_micros,
    uint32_t max_nodes,
    harness_bash_tree **result)
{
    if (result == NULL) return HARNESS_BASH_INVALID_ARGUMENT;
    *result = NULL;
    if ((source == NULL && length != 0) || timeout_micros == 0 || max_nodes == 0)
        return HARNESS_BASH_INVALID_ARGUMENT;
    if (length > HARNESS_BASH_MAX_SOURCE_BYTES) return HARNESS_BASH_SOURCE_TOO_LARGE;
    if (max_nodes > HARNESS_BASH_MAX_NODES) max_nodes = HARNESS_BASH_MAX_NODES;

    parse_deadline deadline;
    if (!make_deadline(timeout_micros, &deadline)) return HARNESS_BASH_PARSER_FAILURE;
    harness_bash_tree *tree = malloc(sizeof(*tree));
    if (tree == NULL) return HARNESS_BASH_OUT_OF_MEMORY;
    TSParser *parser = ts_parser_new();
    if (!ts_parser_set_language(parser, tree_sitter_bash()))
    {
        ts_parser_delete(parser);
        free(tree);
        return HARNESS_BASH_PARSER_FAILURE;
    }

    source_buffer buffer = { (const char *)source, length };
    TSParseOptions options = { .payload = &deadline, .progress_callback = deadline_passed };
    TSTree *syntax = ts_parser_parse_with_options(parser, NULL, (TSInput){
        .payload = &buffer,
        .read = read_source,
        .encoding = TSInputEncodingUTF8,
        .decode = NULL,
    }, options);
    int status = HARNESS_BASH_OK;
    if (syntax == NULL)
    {
        // The language is set, so the only documented reason for no tree is
        // cancellation by the progress callback's deadline.
        status = HARNESS_BASH_TIMED_OUT;
    }
    else
    {
        status = copy_tree(ts_tree_root_node(syntax), max_nodes, tree);
        ts_tree_delete(syntax);
    }
    ts_parser_delete(parser);
    if (status != HARNESS_BASH_OK)
    {
        free(tree);
        return status;
    }
    *result = tree;
    return HARNESS_BASH_OK;
}

HARNESS_BASH_EXPORT uint32_t harness_bash_tree_node_count(const harness_bash_tree *tree)
{
    return tree == NULL ? 0 : tree->count;
}

HARNESS_BASH_EXPORT const harness_bash_node *harness_bash_tree_nodes(const harness_bash_tree *tree)
{
    return tree == NULL ? NULL : tree->nodes;
}

HARNESS_BASH_EXPORT void harness_bash_tree_free(harness_bash_tree *tree)
{
    if (tree == NULL) return;
    free(tree->nodes);
    free(tree);
}
