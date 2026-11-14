using System.Text.Json;

namespace Harness.Server.Tests;

// Reads a recorded Dreaming request (MemoryMaintenanceCoordinator.DreamMessages): the shared contract, the page source,
// then the stage's task turn, which names the stage.
internal static class DreamRequests
{
    internal static int? Stage(JsonElement messages)
    {
        if (messages.GetArrayLength() < 3
            || messages[0].GetProperty("content").GetString() != MemoryMaintenanceCoordinator.DreamContract)
            return null;
        var task = messages[2].GetProperty("content").GetString();
        foreach (var stage in new[] { 1, 2, 3, DreamSkillStage.Stage })
            if (task == MemoryMaintenanceCoordinator.DreamTask(stage)) return stage;
        throw new InvalidDataException("A Dreaming request carried an unknown stage task.");
    }
}
