using System.Text.Json;

internal static class MemoryCompletionSchemas
{
    internal static readonly HarnessJsonSchema Curator = BuildCurator(allowReplacement: true);
    internal static readonly HarnessJsonSchema AdditiveCurator = BuildCurator(allowReplacement: false);

    internal static HarnessJsonSchema CuratorForRequests(bool allowReplacement, IReadOnlyList<Guid>? requestIds)
    {
        var baseline = allowReplacement ? Curator : AdditiveCurator;
        if (requestIds is null) return baseline;
        if (requestIds.Count is < 1 or > MemoryCuratorWorker.BatchSize)
            throw new ArgumentOutOfRangeException(nameof(requestIds));
        // The model selects an admitted identity; it never has to regenerate a
        // UUID. Both counting and generation receive this same owned schema.
        var schema = System.Text.Json.Nodes.JsonNode.Parse(baseline.Schema.GetRawText())!;
        schema["properties"]!["outcomes"]!["items"]!["properties"]!["requestId"] = JsonSerializer.SerializeToNode(new
        {
            type = "string",
            @enum = requestIds.Select(id => id.ToString("D")).ToArray()
        });
        return new HarnessJsonSchema(baseline.Name, JsonSerializer.SerializeToElement(schema));
    }

    private static HarnessJsonSchema BuildCurator(bool allowReplacement) => new(
        allowReplacement ? "memory_curator_decision" : "memory_curator_additions",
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
                        // Branches require different action constants, so they
                        // are disjoint: anyOf accepts exactly the same operations.
                        anyOf = CuratorOperations(allowReplacement)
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

    private static object[] CuratorOperations(bool allowReplacement)
    {
        object full = new
        {
            type = "object",
            additionalProperties = false,
            properties = new
            {
                action = new { @const = allowReplacement ? "upsert" : "create" },
                path = new { type = "string" },
                title = new { type = "string" },
                markdown = new { type = "string" }
            },
            required = new[] { "action", "path", "title", "markdown" }
        };
        object append = new
        {
            type = "object",
            additionalProperties = false,
            properties = new
            {
                action = new { @const = "append" },
                path = new { type = "string" },
                markdown = new { type = "string" }
            },
            required = new[] { "action", "path", "markdown" }
        };
        if (!allowReplacement) return [full, append];
        return [full, append, new
        {
            type = "object",
            additionalProperties = false,
            properties = new
            {
                action = new { @const = "delete" },
                path = new { type = "string" }
            },
            required = new[] { "action", "path" }
        }];
    }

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

    // Stage 2 while the owner learns skills (round 14, "Detection"): Dream's decision plus an optional skillSignals list that
    // Core turns into skill-learning flags (SkillLearningStore.FlagWindowsAsync). Edits are unchanged.
    internal static readonly HarnessJsonSchema DreamWithSkillSignals = BuildDreamWithSkillSignals();

    private static HarnessJsonSchema BuildDreamWithSkillSignals()
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse(Dream.Schema.GetRawText())!;
        schema["properties"]!["skillSignals"] = JsonSerializer.SerializeToNode(new
        {
            type = "array",
            maxItems = MemoryMaintenanceCoordinator.MaxDreamSkillSignals,
            items = new
            {
                type = "object",
                additionalProperties = false,
                properties = new
                {
                    kind = new { type = "string", @enum = MemoryMaintenanceCoordinator.DreamSkillSignalKinds },
                    evidenceMessageIds = new
                    {
                        type = "array",
                        minItems = 1,
                        maxItems = MemoryMaintenanceCoordinator.MaxDreamSkillSignalEvidence,
                        items = new { type = "string" }
                    },
                    note = new { type = "string", maxLength = MemoryMaintenanceCoordinator.MaxDreamSkillSignalNoteRunes }
                },
                required = new[] { "kind", "evidenceMessageIds", "note" }
            }
        });
        return new("memory_dream_decision", JsonSerializer.SerializeToElement(schema));
    }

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
