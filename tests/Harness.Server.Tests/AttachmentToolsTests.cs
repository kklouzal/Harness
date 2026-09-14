using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class AttachmentToolsTests
{
    [Theory]
    [InlineData("{\"path\":\"\\uD800\"}")]
    [InlineData("{\"path\":\"image.png\",\"media_type\":\"\\uDFFF\"}")]
    [InlineData("{\"\\uD800\":\"image.png\"}")]
    public void AttachFileRejectsInvalidUnicodeWithoutThrowing(string json)
    {
        Assert.False(AttachFileTool.TryParseArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains("Unicode", error!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"text\":\"\\uD800\"}")]
    [InlineData("{\"\\uDFFF\":\"hello\"}")]
    public void SpeechRejectsInvalidUnicodeWithoutThrowing(string json)
    {
        Assert.False(TextToSpeechTool.TryParseArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains("Unicode", error!, StringComparison.Ordinal);
    }

    [Fact]
    public void AttachFileDefinitionIsSmallStrictAndWorkspaceOriented()
    {
        var definition = AttachFileTool.ToolDefinition;
        Assert.Equal("attach_file", definition.Name);
        Assert.Contains("next assistant message", definition.Description,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Snapshots bytes", definition.Description,
            StringComparison.OrdinalIgnoreCase);
        Assert.False(definition.InputSchema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(["path"], definition.InputSchema.GetProperty("required")
            .EnumerateArray().Select(value => value.GetString()).ToArray());
        Assert.Equal(FileTools.MaxPathLength, definition.InputSchema
            .GetProperty("properties").GetProperty("path")
            .GetProperty("maxLength").GetInt32());
    }

    [Fact]
    public void AttachFileArgumentsAreStrictAndNormalizeMediaType()
    {
        Assert.True(AttachFileTool.TryParseArguments(
            "{\"path\":\"build/clip.bin\",\"media_type\":\"Audio/WAV\"}",
            out var parsed, out var error));
        Assert.Equal("build/clip.bin", parsed!.Path);
        Assert.Equal("audio/wav", parsed.MediaType);
        Assert.Null(error);

        foreach (var invalid in new[]
                 {
                     "{}",
                     "{\"path\":1}",
                     "{\"path\":\"\"}",
                     "{\"path\":\"a\",\"media_type\":\"not a mime\"}",
                     "{\"path\":\"a\",\"media_type\":\"*/*\"}",
                     "{\"path\":\"a\",\"extra\":true}",
                     "{\"path\":\"a\",\"path\":\"b\"}",
                     "not-json"
                 })
            Assert.False(AttachFileTool.TryParseArguments(
                invalid, out _, out error), invalid);
    }

    [Fact]
    public void TextToSpeechDefinitionKeepsProviderAndVoiceOutOfModelControl()
    {
        var definition = TextToSpeechTool.ToolDefinition;
        Assert.Equal("tts", definition.Name);
        Assert.Contains("When asked for spoken output", definition.Description,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("configured voice", definition.Description,
            StringComparison.OrdinalIgnoreCase);
        var properties = definition.InputSchema.GetProperty("properties");
        Assert.Equal(["text"], properties.EnumerateObject()
            .Select(property => property.Name).ToArray());
        Assert.Equal(ProviderSpeechContract.MaxTextCharacters,
            properties.GetProperty("text").GetProperty("maxLength").GetInt32());
        Assert.False(definition.InputSchema.GetProperty("additionalProperties").GetBoolean());
    }

    [Fact]
    public void TextToSpeechArgumentsTrimOnceAndRejectInvalidShapes()
    {
        Assert.True(TextToSpeechTool.TryParseArguments(
            "{\"text\":\"  Welcome to Harness.  \"}",
            out var parsed, out var error));
        Assert.Equal("Welcome to Harness.", parsed!.Text);
        Assert.Null(error);

        Assert.False(TextToSpeechTool.TryParseArguments("{}", out _, out _));
        Assert.False(TextToSpeechTool.TryParseArguments(
            "{\"text\":\"   \"}", out _, out _));
        Assert.False(TextToSpeechTool.TryParseArguments(
            JsonSerializer.Serialize(new
            {
                text = new string('x', ProviderSpeechContract.MaxTextCharacters + 1)
            }), out _, out _));
        Assert.False(TextToSpeechTool.TryParseArguments(
            "{\"text\":\"hello\",\"voice\":\"custom\"}", out _, out _));
        Assert.False(TextToSpeechTool.TryParseArguments(
            "{\"text\":\"hello\",\"provider\":\"custom\"}", out _, out _));
        Assert.False(TextToSpeechTool.TryParseArguments(
            "{\"text\":\"a\",\"text\":\"b\"}", out _, out _));
    }
}
