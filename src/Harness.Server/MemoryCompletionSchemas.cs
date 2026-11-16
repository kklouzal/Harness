using System.Text.Json;

internal static class MemoryCompletionSchemas
{
    internal static readonly HarnessJsonSchema Curator = BuildCurator(allowReplacement: true);
    internal static readonly HarnessJsonSchema AdditiveCurator = BuildCurator(allowReplacement: false);

    internal static readonly HarnessJsonSchema ChangeCurator = BuildChangeCurator();

    internal static HarnessJsonSchema CuratorForRequests(bool allowReplacement, IReadOnlyList<Guid>? requestIds) =>
        CuratorForRequests(allowReplacement ? CuratorMode.Revision : CuratorMode.AdditionsOnly, requestIds);

    // blockIds: a change review's addressable blocks (MemoryCuratorChangeReview.BlockView); replace and insert_after may
    // name only these. addition: whether append, create and insert_after are offered (the two-step edit offers them only when
    // its locate step asked for new text).
    internal static HarnessJsonSchema CuratorForRequests(CuratorMode mode, IReadOnlyList<Guid>? requestIds,
        IReadOnlyList<Guid>? needsChangeIds = null, IReadOnlyList<string>? blockIds = null, bool addition = true)
    {
        var baseline = mode switch
        {
            CuratorMode.Revision => Curator,
            CuratorMode.Change => blockIds is null && addition ? ChangeCurator : BuildChangeCurator(blockIds, addition),
            _ => AdditiveCurator
        };
        if (requestIds is null) return baseline;
        if (requestIds.Count is < 1 or > MemoryCuratorWorker.BatchSize)
            throw new ArgumentOutOfRangeException(nameof(requestIds));
        var eligible = (needsChangeIds ?? []).Where(requestIds.Contains).ToArray();
        if (mode != CuratorMode.AdditionsOnly && eligible.Length > 0) throw new ArgumentException("needs_change is additive-only.", nameof(needsChangeIds));
        // The model selects an admitted identity; it never has to regenerate a
        // UUID. Both counting and generation receive this same owned schema.
        var schema = System.Text.Json.Nodes.JsonNode.Parse(baseline.Schema.GetRawText())!;
        var items = schema["properties"]!["outcomes"]!["items"]!;
        var others = requestIds.Except(eligible).ToArray();
        System.Text.Json.Nodes.JsonNode Shape(IReadOnlyList<Guid> ids, bool needsChange)
        {
            var shape = items.DeepClone();
            shape["properties"]!["requestId"] = JsonSerializer.SerializeToNode(new
            {
                type = "string",
                @enum = ids.Select(id => id.ToString("D")).ToArray()
            });
            if (needsChange)
                shape["properties"]!["status"] = JsonSerializer.SerializeToNode(new { type = "string", @enum = AdditiveStatuses.Append("needs_change").ToArray() });
            return shape;
        }
        // Only a nomination with change authority may wait for a change review (E34): its id gets its own outcome shape.
        // The shapes differ in their requestId enums, so anyOf accepts exactly one per outcome.
        schema["properties"]!["outcomes"]!["items"] = eligible.Length == 0 ? Shape(requestIds, false)
            : others.Length == 0 ? Shape(eligible, true)
            : JsonSerializer.SerializeToNode(new { anyOf = new[] { Shape(eligible, true), Shape(others, false) } });
        return new HarnessJsonSchema(baseline.Name, JsonSerializer.SerializeToElement(schema));
    }

    // The two-step change review's locate step (MemoryCuratorChangeReview.LocatePrompt): which supplied blocks the change
    // affects, whether it needs new text, which recall records it withdraws, or why it changes nothing.
    internal static HarnessJsonSchema ChangeLocate(IReadOnlyList<string> blockIds) => new("memory_curator_change_locate",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            properties = new
            {
                blocks = new { type = "array", maxItems = MemoryCuratorChangeReview.MaxLocatedBlocks, items = new { type = "string", @enum = blockIds.ToArray() } },
                newText = new { type = "boolean" },
                deletePages = new { type = "array", maxItems = MemoryCuratorWorker.MaxOperations, items = new { type = "string" } },
                suppressMemoryIds = new { type = "array", maxItems = MemoryCuratorWorker.MaxContextMemories, items = new { type = "string" } },
                decision = new { type = "string", @enum = new[] { "change", "already_represented", "not_retained", "deferred" } },
                reason = new { type = "string" },
                loadPageIds = new { type = "array", maxItems = 4, items = new { type = "string" } }
            },
            required = new[] { "blocks", "newText", "deletePages", "suppressMemoryIds", "decision", "reason", "loadPageIds" }
        }));

    private static readonly string[] AdditiveStatuses = ["applied", "already_represented", "not_retained", "deferred"];

    private static HarnessJsonSchema BuildChangeCurator(IReadOnlyList<string>? blockIds = null, bool addition = true)
    {
        object Operation(string action, params string[] fields)
        {
            var properties = new Dictionary<string, object> { ["action"] = new { @const = action } };
            foreach (var field in fields)
                properties[field] = field is "block" or "from" or "through" && blockIds is not null
                    ? new { type = "string", @enum = blockIds.ToArray() } : new { type = "string" };
            return new { type = "object", additionalProperties = false, properties, required = properties.Keys.ToArray() };
        }
        var operations = new List<object>();
        if (blockIds is null || blockIds.Count > 0)
        {
            operations.Add(Operation("replace", "block", "with"));
            operations.Add(Operation("replace_range", "from", "through", "with"));
        }
        if (addition)
        {
            if (blockIds is null || blockIds.Count > 0) operations.Add(Operation("insert_after", "block", "markdown"));
            operations.Add(Operation("append", "path", "markdown"));
            operations.Add(Operation("create", "path", "title", "markdown"));
        }
        operations.Add(Operation("delete", "path"));
        return new("memory_curator_change_review", JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            properties = new
            {
                operations = new
                {
                    type = "array",
                    maxItems = MemoryCuratorWorker.MaxOperations,
                    items = new { anyOf = operations.ToArray() }
                },
                outcomes = new
                {
                    type = "array",
                    maxItems = 1,
                    items = new
                    {
                        type = "object",
                        additionalProperties = false,
                        properties = new
                        {
                            requestId = new { type = "string" },
                            status = new { type = "string", @enum = new[] { "updated", "removed", "applied", "already_represented", "not_retained", "deferred" } },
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
                memories = new
                {
                    type = "array",
                    maxItems = MemoryMaintenanceCoordinator.MaxDreamCandidates,
                    items = new
                    {
                        type = "object",
                        additionalProperties = false,
                        properties = new
                        {
                            content = new { type = "string" },
                            evidenceMessageIds = new
                            {
                                type = "array",
                                minItems = 1,
                                maxItems = MemoryMaintenanceCoordinator.MaxDreamEvidenceMessages,
                                items = new { type = "string" }
                            }
                        },
                        required = new[] { "content", "evidenceMessageIds" }
                    }
                }
            },
            required = new[] { "memories" }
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
