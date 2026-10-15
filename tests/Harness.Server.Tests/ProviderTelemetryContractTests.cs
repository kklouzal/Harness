using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderTelemetryContractTests
{
    [Fact]
    public void NewObservationFieldsRoundTripWithoutReplacingNativeMetrics()
    {
        var metrics = new HarnessProviderMetrics(InputTokens: 100, CachedInputTokens: 40,
            OutputTokens: 10, TimeToFirstTokenMilliseconds: 12, InputProcessingMilliseconds: 50,
            GenerationMilliseconds: 20, InputTokensPerSecond: 123, OutputTokensPerSecond: 456,
            ClientTimeToFirstTokenMilliseconds: 0, DerivedInputTokensPerSecond: 1200,
            DerivedOutputTokensPerSecond: 500, InputPreparationMilliseconds: 7.5);

        var json = ProviderTelemetryContract.SerializeMetrics(metrics);

        Assert.Equal(metrics, ProviderTelemetryContract.DeserializeMetrics(json));
        using var document = JsonDocument.Parse(json!);
        Assert.Equal(7.5, document.RootElement.GetProperty("inputPreparationMilliseconds").GetDouble());
        Assert.Equal(0, document.RootElement.GetProperty("clientTimeToFirstTokenMilliseconds").GetDouble());
        Assert.Equal(456, document.RootElement.GetProperty("outputTokensPerSecond").GetDouble());
        Assert.Equal(500, document.RootElement.GetProperty("derivedOutputTokensPerSecond").GetDouble());
    }

    [Fact]
    public void LegacySparseMetricsKeepNewObservationsUnknown()
    {
        var metrics = ProviderTelemetryContract.DeserializeMetrics("{\"generationMilliseconds\":25}")!;
        Assert.Equal(25, metrics.GenerationMilliseconds);
        Assert.Null(metrics.ClientTimeToFirstTokenMilliseconds);
        Assert.Null(metrics.DerivedInputTokensPerSecond);
        Assert.Null(metrics.DerivedOutputTokensPerSecond);
        Assert.Null(metrics.InputPreparationMilliseconds);
        Assert.Equal(metrics, ProviderTelemetryContract.DeserializeMetrics(
            ProviderTelemetryContract.SerializeMetrics(metrics)));
    }

    [Fact]
    public void NonIntegerPhaseAveragesKeepTheirExactDoubleValueAcrossStorage()
    {
        var metrics = new HarnessProviderMetrics(InputTokens: 123, CachedInputTokens: 45,
            OutputTokens: 7, InputProcessingMilliseconds: 0.7, GenerationMilliseconds: 0.3,
            DerivedInputTokensPerSecond: 111428.57142857143,
            DerivedOutputTokensPerSecond: 23333.333333333336);
        Assert.Equal(metrics, ProviderTelemetryContract.DeserializeMetrics(
            ProviderTelemetryContract.SerializeMetrics(metrics)));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-1)]
    public void InvalidObservationNumbersFailValidation(double value)
    {
        Assert.Throws<ProviderProtocolException>(() => ProviderTelemetryContract.ValidateMetrics(
            new(ClientTimeToFirstTokenMilliseconds: value)));
        Assert.Throws<ProviderProtocolException>(() => ProviderTelemetryContract.ValidateMetrics(
            new(InputPreparationMilliseconds: value)));
        Assert.Throws<ProviderProtocolException>(() => ProviderTelemetryContract.ValidateMetrics(
            new(InputTokens: 10, CachedInputTokens: 5, InputProcessingMilliseconds: 5,
                DerivedInputTokensPerSecond: value)));
        Assert.Throws<ProviderProtocolException>(() => ProviderTelemetryContract.ValidateMetrics(
            new(OutputTokens: 10, GenerationMilliseconds: 5, DerivedOutputTokensPerSecond: value)));
    }

    [Fact]
    public void DerivedFieldsRequireMatchingCountersDurationsAndFormula()
    {
        HarnessProviderMetrics[] invalid =
        [
            new(InputTokens: 10, InputProcessingMilliseconds: 5, DerivedInputTokensPerSecond: 1000),
            new(InputTokens: 10, CachedInputTokens: 5, DerivedInputTokensPerSecond: 1000),
            new(InputTokens: 10, CachedInputTokens: 5, InputProcessingMilliseconds: 0, DerivedInputTokensPerSecond: 1000),
            new(InputTokens: 10, CachedInputTokens: 5, InputProcessingMilliseconds: 5, DerivedInputTokensPerSecond: 999),
            new(GenerationMilliseconds: 5, DerivedOutputTokensPerSecond: 2000),
            new(OutputTokens: 10, DerivedOutputTokensPerSecond: 2000),
            new(OutputTokens: 10, GenerationMilliseconds: 0, DerivedOutputTokensPerSecond: 2000),
            new(OutputTokens: 10, GenerationMilliseconds: 5, DerivedOutputTokensPerSecond: 1999)
        ];
        foreach (var metrics in invalid)
            Assert.Throws<ProviderProtocolException>(() => ProviderTelemetryContract.ValidateMetrics(metrics));
        Assert.Throws<InvalidOperationException>(() => ProviderTelemetryContract.DeserializeMetrics(
            "{\"outputTokens\":10,\"generationMilliseconds\":5,\"derivedOutputTokensPerSecond\":1999}"));
    }

    [Fact]
    public void ZeroObservedTimeAndZeroNumeratorAreKnownValues()
    {
        Assert.NotNull(ProviderTelemetryContract.ValidateMetrics(new(ClientTimeToFirstTokenMilliseconds: 0)));
        Assert.Equal(0, ProviderTelemetryContract.PhaseAverage(0, 10));
        Assert.Null(ProviderTelemetryContract.PhaseAverage(0, 0));
        Assert.Null(ProviderTelemetryContract.PhaseAverage(1, double.Epsilon));
        Assert.Null(ProviderTelemetryContract.PhaseAverage(1, null));
    }
}
