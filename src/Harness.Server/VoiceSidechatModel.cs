// Adapted from Pipecat Sidechat's pinned BSD-2-Clause ONNX runtime.
// Copyright (c) 2024–2026, Daily. See SidechatModel/NOTICE.md.

using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;

/// <summary>The evaluated Sidechat agent-1x int8 model. Dispose only after callers have joined.</summary>
internal sealed class VoiceSidechatModel : IVoiceSidechatModel
{
    private const int ContextLength = 320;
    private const int LineLength = 96;
    private const int ContextCacheCapacity = 16;
    private const string ContextGraph = "context-int8.onnx";
    private const string LineGraph = "line-int8.onnx";
    private const string TokenizerFile = "tokenizer.json";
    private const string ModelConfig = "config.json";
    private static readonly (string Name, string Hash)[] Artifacts =
    [
        (ContextGraph, "b1b49b618e5f744727808c8f0bed87f7d185452d4095669bbb6d6f915729afcb"),
        (LineGraph, "2214091259048019a78772021cfee849f57c305499db9162e1f70e9d49919635"),
        (TokenizerFile, "6c8aaa9a542084f2457eab775d4eeb51f92a70c0fd9de28d5edb0ddec3c08d30"),
        (ModelConfig, "2d5f6336d8f712745d038a7915d38f324605da2a83345d9da34ad11ccacc7710"),
    ];

    private readonly InferenceSession _contextModel;
    private readonly InferenceSession _lineModel;
    private readonly AudienceTokenizer _tokenizer;
    private readonly double _respondTemperature;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, LinkedListNode<(string Text, EncodedContext Context)>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Text, EncodedContext Context)> _recency = new();

    private sealed record EncodedContext(float[] States, long[] Shape, long[] Mask);

    internal sealed record ModelInput(string ContextText, long[] ContextIds, string LineText, long[] LineIds, float[] Features);

    private VoiceSidechatModel(InferenceSession contextModel, InferenceSession lineModel, AudienceTokenizer tokenizer, double respondTemperature) =>
        (_contextModel, _lineModel, _tokenizer, _respondTemperature) = (contextModel, lineModel, tokenizer, respondTemperature);

    internal static VoiceSidechatModel Load(string directory)
    {
        // Assets are immutable in the server image. Verify the independent pins before opening either graph.
        foreach (var (name, hash) in Artifacts)
        {
            using var file = File.OpenRead(Path.Combine(directory, name));
            if (!SHA256.HashData(file).AsSpan().SequenceEqual(Convert.FromHexString(hash)))
                throw new InvalidDataException($"Pinned Sidechat artifact {name} failed digest verification.");
        }

        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, ModelConfig)));
        var root = config.RootElement;
        if (root.GetProperty("input_version").GetString() != VoiceSidechatFeatures.InputVersion
            || root.GetProperty("ctx_len").GetInt32() != ContextLength || root.GetProperty("line_len").GetInt32() != LineLength)
            throw new InvalidDataException("Sidechat model input format does not match its pinned renderer.");
        var temperature = root.GetProperty("temperatures").GetProperty("respond").GetDouble();
        var tokenizer = AudienceTokenizer.Load(Path.Combine(directory, TokenizerFile));
        using var options = new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        var context = new InferenceSession(Path.Combine(directory, ContextGraph), options);
        try
        {
            var line = new InferenceSession(Path.Combine(directory, LineGraph), options);
            return new(context, line, tokenizer, temperature);
        }
        catch
        {
            context.Dispose();
            throw;
        }
    }

    internal ModelInput Project(VoiceSidechatRequest request)
    {
        var historyStart = Math.Max(0, request.History.Count - VoiceSidechatPolicy.HistoryLimit);
        var start = historyStart;
        string contextText;
        long[] contextIds;
        while (true)
        {
            contextText = VoiceSidechatFeatures.HistoryText(request.Agent, request.History, start);
            // One extra token establishes that a suffix is too long without changing its evaluated prefix.
            contextIds = _tokenizer.EncodePrefix(contextText, ContextLength + 1);
            if (contextIds.Length <= ContextLength || start == request.History.Count) break;
            start++;
        }
        if (contextIds.Length > ContextLength) Array.Resize(ref contextIds, ContextLength);
        // The line and numeric features use all eight turns, even when the context tower drops some of them.
        var lineText = VoiceSidechatFeatures.LineText(request, historyStart);
        return new(contextText, contextIds, lineText, _tokenizer.EncodePrefix(lineText, LineLength),
            VoiceSidechatFeatures.Numbers(request, historyStart));
    }

    public double Score(VoiceSidechatRequest request)
    {
        var input = Project(request);
        var context = GetContext(input.ContextText, input.ContextIds);
        using var ids = OrtValue.CreateTensorValueFromMemory(input.LineIds, [1, input.LineIds.Length]);
        using var mask = OrtValue.CreateTensorValueFromMemory(Mask(input.LineIds.Length), [1, input.LineIds.Length]);
        using var states = OrtValue.CreateTensorValueFromMemory(context.States, context.Shape);
        using var contextMask = OrtValue.CreateTensorValueFromMemory(context.Mask, [1, context.Mask.Length]);
        using var features = OrtValue.CreateTensorValueFromMemory(input.Features, [1, input.Features.Length]);
        using var run = new RunOptions();
        using var outputs = _lineModel.Run(run, ["ids", "mask", "ctx", "ctx_mask", "num"],
            [ids, mask, states, contextMask, features], _lineModel.OutputNames);
        var logit = outputs[1].GetTensorDataAsSpan<float>()[0];
        var probability = 1.0 / (1.0 + Math.Exp(-logit / _respondTemperature));
        if (double.IsNaN(probability)) throw new InvalidDataException("Sidechat returned an invalid probability.");
        return RoundProbability(probability);
    }

    private EncodedContext GetContext(string text, long[] ids)
    {
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(text, out var hit))
            {
                _recency.Remove(hit);
                _recency.AddFirst(hit);
                return hit.Value.Context;
            }
        }

        var mask = Mask(ids.Length);
        using var idsValue = OrtValue.CreateTensorValueFromMemory(ids, [1, ids.Length]);
        using var maskValue = OrtValue.CreateTensorValueFromMemory(mask, [1, mask.Length]);
        using var run = new RunOptions();
        using var outputs = _contextModel.Run(run, ["ids", "mask"], [idsValue, maskValue], _contextModel.OutputNames);
        var result = new EncodedContext(outputs[0].GetTensorDataAsSpan<float>().ToArray(),
            outputs[0].GetTensorTypeAndShape().Shape, mask);
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(text, out var raced)) return raced.Value.Context;
            _cache[text] = _recency.AddFirst((text, result));
            if (_cache.Count > ContextCacheCapacity)
            {
                _cache.Remove(_recency.Last!.Value.Text);
                _recency.RemoveLast();
            }
        }
        return result;
    }

    private static long[] Mask(int length)
    {
        var result = new long[length];
        Array.Fill(result, 1L);
        return result;
    }

    // Python round(probability, 6) quantizes the exact binary double. Rounding a multiplied double can add a
    // second rounding at a half-micro threshold. The at-most-53-bit significand times 10^6 fits UInt128.
    private static double RoundProbability(double probability)
    {
        var bits = BitConverter.DoubleToUInt64Bits(probability);
        var shift = 1075 - (int)(bits >> 52);
        if (shift >= 128) return 0;
        var significand = (bits & ((1UL << 52) - 1)) | (1UL << 52);
        var numerator = (UInt128)significand * 1_000_000;
        var whole = numerator >> shift;
        var half = (UInt128)1 << (shift - 1);
        var remainder = numerator & ((half << 1) - 1);
        if (remainder > half || remainder == half && (whole & 1) != 0) whole++;
        return (double)whole / 1_000_000;
    }

    public void Dispose()
    {
        _contextModel.Dispose();
        _lineModel.Dispose();
    }
}
