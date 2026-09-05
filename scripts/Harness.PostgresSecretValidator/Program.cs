using Npgsql;
using System.Data.Common;

const string requiredDatabase = "harness_test";

if (args.Length != 4)
{
    Console.Error.WriteLine("error: expected decoded host, port, username, and database metadata");
    return 64;
}

var input = await Console.In.ReadToEndAsync();
try
{
    var separator = input.IndexOf('\0');
    if (separator <= 0 || separator == input.Length - 1)
        throw new InvalidOperationException("password metadata or connection string is missing");
    var metadataPassword = input[..separator];
    var connectionString = input[(separator + 1)..];
    var selectorKeys = ReadKeys(connectionString);
    RequireExactlyOne(selectorKeys, "Database", "DB");
    RequireExactlyOne(selectorKeys, "Host", "Server");
    RequireExactlyOne(selectorKeys, "Port");
    RequireExactlyOne(selectorKeys, "Username", "User ID", "UserId", "User Name", "UID");
    RequireExactlyOne(selectorKeys, "Password");

    _ = new DbConnectionStringBuilder { ConnectionString = connectionString };

    var builder = new NpgsqlConnectionStringBuilder(connectionString);
    if (!string.Equals(builder.Database, requiredDatabase, StringComparison.Ordinal)
        || !string.Equals(args[3], requiredDatabase, StringComparison.Ordinal))
    {
        throw new InvalidOperationException("database selector is not the required test database");
    }

    if (!string.Equals(builder.Host, args[0], StringComparison.OrdinalIgnoreCase)
        || !int.TryParse(args[1], out var metadataPort)
        || metadataPort is < 1 or > 65535
        || builder.Port != metadataPort
        || !string.Equals(builder.Username, args[2], StringComparison.Ordinal)
        || !string.Equals(builder.Password, metadataPassword, StringComparison.Ordinal))
    {
        throw new InvalidOperationException("connection string does not match Secret metadata fields");
    }
}
catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidOperationException)
{
    Console.Error.WriteLine("error: connection string failed PostgreSQL test-target validation");
    return 65;
}

return 0;

static void RequireExactlyOne(IReadOnlyList<string> keys, params string[] aliases)
{
    var count = keys.Count(key => aliases.Contains(key, StringComparer.OrdinalIgnoreCase));
    if (count != 1)
        throw new InvalidOperationException($"connection string must contain exactly one {aliases[0]} selector");
}

static IReadOnlyList<string> ReadKeys(string connectionString)
{
    var keys = new List<string>();
    var position = 0;
    while (position < connectionString.Length)
    {
        while (position < connectionString.Length &&
               (connectionString[position] == ';' || char.IsWhiteSpace(connectionString[position]))) position++;
        if (position == connectionString.Length) break;

        var keyStart = position;
        while (position < connectionString.Length && connectionString[position] != '=')
        {
            if (connectionString[position] == ';')
                throw new FormatException("selector has no value");
            position++;
        }
        if (position == connectionString.Length) throw new FormatException("selector has no value");
        var key = connectionString[keyStart..position].Trim();
        if (key.Length == 0) throw new FormatException("selector has no key");
        keys.Add(key);
        position++;

        char? quote = null;
        while (position < connectionString.Length)
        {
            var current = connectionString[position++];
            if (quote is null)
            {
                if (current is '\'' or '"') quote = current;
                else if (current == ';') break;
            }
            else if (current == quote)
            {
                if (position < connectionString.Length && connectionString[position] == quote) position++;
                else quote = null;
            }
        }
        if (quote is not null) throw new FormatException("unterminated quoted value");
    }
    return keys;
}
