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
                        oneOf = new object[]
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
                suppressMemoryIds = new
                {
                    type = "array",
                    maxItems = MemoryCuratorWorker.MaxContextMemories,
                    items = new { type = "string" }
                }
            },
            required = new[] { "operations", "suppressMemoryIds" }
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
                            deletePageIds = new
                            {
                                type = "array",
                                items = new { type = "string" }
                            }
                        },
                        required = new[] { "keepPageId", "deletePageIds" }
                    }
                }
            },
            required = new[] { "groups" }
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
