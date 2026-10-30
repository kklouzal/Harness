using System.Text.Json;

internal static class MemoryCompletionSchemas
{
    internal static readonly HarnessJsonSchema Curator = new(
        "memory_curator_decision",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            properties = new
            {
                operations = new
                {
                    type = "array",
                    maxItems = MemoryCuratorWorker.MaxOperations,
                    items = new
                    {
                        // Both branches require different action constants, so they
                        // are disjoint: anyOf accepts exactly the same operations.
                        anyOf = new object[]
                        {
                            new
                            {
                                type = "object",
                                additionalProperties = false,
                                properties = new
                                {
                                    action = new { @const = "upsert" },
                                    path = new { type = "string" },
                                    title = new { type = "string" },
                                    markdown = new { type = "string" },
                                    existingPageId = new { type = new[] { "string", "null" } },
                                    existingUpdatedAt = new { type = new[] { "string", "null" } }
                                },
                                required = new[]
                                {
                                    "action", "path", "title", "markdown",
                                    "existingPageId", "existingUpdatedAt"
                                }
                            },
                            new
                            {
                                type = "object",
                                additionalProperties = false,
                                properties = new
                                {
                                    action = new { @const = "delete" },
                                    path = new { type = "string" },
                                    existingPageId = new { type = "string" },
                                    existingUpdatedAt = new { type = "string" }
                                },
                                required = new[]
                                {
                                    "action", "path", "existingPageId", "existingUpdatedAt"
                                }
                            }
                        }
                    }
                },
                outcomes = new
                {
                    type = "array",
                    maxItems = MemoryCuratorWorker.BatchSize,
                    items = new
                    {
                        type = "object",
                        additionalProperties = false,
                        properties = new
                        {
                            requestId = new { type = "string" },
                            status = new { type = "string", @enum = new[] { "applied", "already_represented", "not_retained", "deferred" } },
                            reason = new { type = "string" },
                            pagePaths = new { type = "array", maxItems = MemoryCuratorWorker.MaxOperations, items = new { type = "string" } }
                        },
                        required = new[] { "requestId", "status", "reason", "pagePaths" }
                    }
                },
                loadPageIds = new { type = "array", maxItems = 4, items = new { type = "string" } },
                suppressMemoryIds = new
                {
                    type = "array",
                    maxItems = MemoryCuratorWorker.MaxContextMemories,
                    items = new { type = "string" }
                }
            },
            required = new[] { "operations", "suppressMemoryIds", "outcomes", "loadPageIds" }
        }));

    internal static readonly HarnessJsonSchema Dream = new(
        "memory_dream_decision",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            properties = new
            {
                edits = new
                {
                    type = "array",
                    maxItems = MemoryMaintenanceCoordinator.MaxDreamCandidates,
                    items = new
                    {
                        type = "object",
                        additionalProperties = false,
                        properties = new
                        {
                            action = new
                            {
                                type = "string",
                                @enum = new[] { "remember", "revise", "forget" }
                            },
                            content = new { type = "string" },
                            evidenceMessageIds = new
                            {
                                type = "array",
                                minItems = 1,
                                maxItems = MemoryMaintenanceCoordinator.MaxDreamEvidenceMessages,
                                items = new { type = "string" }
                            }
                        },
                        required = new[] { "action", "content", "evidenceMessageIds" }
                    }
                }
            },
            required = new[] { "edits" }
        }));

    internal static readonly HarnessJsonSchema Consolidation = new(
        "memory_consolidation_decision",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            properties = new
            {
                updates = new
                {
                    type = "array",
                    maxItems = 3,
                    items = new
                    {
                        type = "object",
                        additionalProperties = false,
                        properties = new { pageId = new { type = "string" }, title = new { type = "string" }, markdown = new { type = "string" } },
                        required = new[] { "pageId", "title", "markdown" }
                    }
                },
                groups = new
                {
                    type = "array",
                    maxItems = MemoryMaintenanceCoordinator.MaxConsolidationGroups,
                    items = new
                    {
                        type = "object",
                        additionalProperties = false,
                        properties = new
                        {
                            keepPageId = new { type = "string" },
                            // Constrained decoding cannot then emit a "keep only"
                            // group, which validation rejects (live replay).
                            deletePageIds = new
                            {
                                type = "array",
                                minItems = 1,
                                maxItems = MemoryMaintenanceCoordinator.MaxConsolidationDeletes,
                                items = new { type = "string" }
                            }
                        },
                        required = new[] { "keepPageId", "deletePageIds" }
                    }
                }
            },
            required = new[] { "groups", "updates" }
        }));

    internal static readonly HarnessJsonSchema ConsolidationChunk = new(
        "memory_consolidation_chunk_decision",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            properties = new
            {
                covered = new { type = "boolean" }
            },
            required = new[] { "covered" }
        }));

}
