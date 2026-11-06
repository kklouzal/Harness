using System.Runtime.CompilerServices;
using Xunit;

namespace Harness.Server.Tests;

public sealed class PostgresTestSupportTests
{
    // Test explorers and failure reports locate a test through the source information its attribute carries. Both
    // database attributes must forward their own caller's file and line, not the attribute constructor's.
    [Fact]
    public void DatabaseTestAttributesReportTheirCallersSourceLocation()
    {
        (FactAttribute[] attributes, var line) = ([new PostgreSqlTheoryAttribute(), new PostgreSqlFactAttribute()], LineHere());
        foreach (var attribute in attributes)
        {
            Assert.EndsWith(nameof(PostgresTestSupportTests) + ".cs", attribute.SourceFilePath, StringComparison.Ordinal);
            Assert.Equal(line, attribute.SourceLineNumber);
        }
    }

    private static int LineHere([CallerLineNumber] int line = 0) => line;
}
