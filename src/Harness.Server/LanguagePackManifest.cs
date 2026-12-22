using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

/// <summary>
/// Versioned language-pack manifest (<c>harness.language-pack/1</c>; docs/language-packs.md).
/// A pack pins upstream release artifacts by URL, exact size and sha256, and declares how its
/// language server, optional linters (diagnostics-only language servers) and optional formatter
/// are launched. The parser is strict: unknown or duplicate properties, unresolved placeholders
/// and out-of-range values are rejected with the JSON path of the first problem.
/// </summary>
internal sealed partial record LanguagePackManifest(
    string Id,
    string Version,
    string Language,
    string Summary,
    IReadOnlyList<LanguagePackFilePattern> Files,
    IReadOnlyList<LanguagePackRequirement> Requires,
    IReadOnlyList<LanguagePackComponent> Components,
    LanguagePackServer LanguageServer,
    IReadOnlyList<LanguagePackServer> Linters,
    LanguagePackFormatter? Formatter,
    LanguagePackToolchain Toolchain,
    IReadOnlyList<string> DefaultIgnores,
    string Notes,
    string Sha256)
{
    /// <summary>On-demand project-wide checks (<c>project_checks</c>, 0–2); docs/language-packs.md#project-checks.</summary>
    internal IReadOnlyList<LanguagePackProjectCheck> ProjectChecks { get; init; } = [];

    internal const string Schema = "harness.language-pack/1";
    internal const int MaximumManifestBytes = 65_536;
    internal const long MaximumArtifactBytes = 1L << 32;
    internal const long MaximumUnpackedBytes = 8L << 30;
    internal const int MaximumEntries = 100_000;

    // Names that the execution environment owns (ExecTool.ApplyEnvironment) or that change how
    // every process loads code; a pack can neither replace nor inject them.
    private static readonly HashSet<string> ReservedEnvironment = new(StringComparer.Ordinal)
    {
        "PATH", "HOME", "TMPDIR", "SHELL", "LANG", "LC_ALL", "TZ", "DEBIAN_FRONTEND", "TMUX_TMPDIR",
        "BASH_ENV", "ENV", "IFS", "CDPATH", "PROMPT_COMMAND", "GCONV_PATH", "HOSTALIASES", "PWD", "OLDPWD"
    };

    internal long DownloadBytes => Components.Sum(component => component.Artifact.Bytes);

    internal bool Matches(string fileName) => LanguageIdFor(fileName) is not null;

    /// <summary>The LSP language identifier for a file name, or null when no pattern matches.</summary>
    internal string? LanguageIdFor(string fileName)
    {
        foreach (var pattern in Files)
            if (pattern.Matches(fileName)) return pattern.LanguageId;
        return null;
    }

    internal static LanguagePackManifest Parse(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length is 0 or > MaximumManifestBytes)
            throw new LanguagePackManifestException("$", $"manifest must be 1–{MaximumManifestBytes} bytes");
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException exception)
        {
            throw new LanguagePackManifestException("$", "manifest is not valid JSON: " + exception.Message);
        }
        using (document)
        {
            var sha256 = Convert.ToHexString(SHA256.HashData(utf8)).ToLowerInvariant();
            return new Reader(sha256).Read(document.RootElement);
        }
    }

    /// <summary>
    /// Expands the placeholders of a launch string: <c>${component:ID}</c> (the extracted component
    /// directory), <c>${tool:NAME}</c> (a required image tool), <c>${pack}</c> (the pack directory),
    /// and, where the context provides them, <c>${root}</c> (the execution root) and <c>${file}</c>
    /// (the target file). Validation has already proved every reference resolvable.
    /// </summary>
    internal string Expand(string value, string packDirectory, string? root = null, string? file = null, string? scratch = null) =>
        PlaceholderPattern().Replace(value, match =>
        {
            var kind = match.Groups["kind"].Value;
            var name = match.Groups["name"].Value;
            return kind switch
            {
                "component" => Path.Combine(packDirectory, "components", name),
                "tool" => Requires.Single(requirement => requirement.Name == name).Path,
                "pack" => packDirectory,
                "root" => root ?? throw new InvalidOperationException("Placeholder ${root} has no execution root here."),
                "file" => file ?? throw new InvalidOperationException("Placeholder ${file} has no target file here."),
                "scratch" => scratch ?? throw new InvalidOperationException("Placeholder ${scratch} has no check directory here."),
                _ => throw new InvalidOperationException("Unknown language-pack placeholder.")
            };
        });

    /// <summary>Expands placeholders in every string of a JSON value (initialization options, settings).</summary>
    internal JsonNode? ExpandJson(JsonNode? value, string packDirectory, string root) => value switch
    {
        null => null,
        JsonObject item => new JsonObject(item.Select(property =>
            KeyValuePair.Create(property.Key, ExpandJson(property.Value, packDirectory, root)))),
        JsonArray items => new JsonArray(items.Select(entry => ExpandJson(entry, packDirectory, root)).ToArray()),
        JsonValue scalar when scalar.TryGetValue<string>(out var text) => JsonValue.Create(Expand(text, packDirectory, root)),
        _ => value.DeepClone()
    };

    [GeneratedRegex(@"\$\{(?<kind>component|tool|pack|root|file|scratch)(?::(?<name>[a-z][a-z0-9-]{0,31}))?\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderPattern();

    /// <summary>The check id the project-diagnostics view uses for language-server findings; no pack check may use it.</summary>
    internal const string ReservedCheckId = "language-server";

    /// <summary>A project check's file list: one whole argument that becomes one argument per file.</summary>
    internal const string FilesPlaceholder = "${files}";

    [GeneratedRegex(@"^(?=.{1,64}\z)[A-Za-z0-9.+_*-]*[A-Za-z0-9+_*-][A-Za-z0-9.+_*-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex MarkerPattern();

    [GeneratedRegex(@"^[a-z][a-z0-9-]{0,31}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    [GeneratedRegex(@"^[0-9A-Za-z][0-9A-Za-z.+_-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[a-z][a-z0-9_.-]{0,31}\z", RegexOptions.CultureInvariant)]
    private static partial Regex LanguageIdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9.+ ()-]{1,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex LicencePattern();

    [GeneratedRegex(@"^[A-Z_][A-Z0-9_]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentNamePattern();

    [GeneratedRegex(@"^(\*\.[A-Za-z0-9+_-][A-Za-z0-9.+_-]{0,31}|[A-Za-z0-9+_-][A-Za-z0-9.+_-]{0,63})\z", RegexOptions.CultureInvariant)]
    private static partial Regex FilePatternPattern();

    private sealed class Reader(string sha256)
    {
        private readonly HashSet<string> _components = new(StringComparer.Ordinal);
        private readonly HashSet<string> _tools = new(StringComparer.Ordinal);

        internal LanguagePackManifest Read(JsonElement root)
        {
            var manifest = Object(root, "$", ["schema", "id", "version", "language", "summary", "files", "requires",
                "components", "language_server", "linters", "formatter", "toolchain", "default_ignores", "notes", "project_checks"],
                ["schema", "id", "version", "language", "summary", "files", "components", "language_server"]);
            if (String(manifest, "$", "schema", 64) != Schema)
                throw new LanguagePackManifestException("$.schema", $"must be \"{Schema}\"");
            var id = Identifier(manifest, "$", "id");
            var version = VersionText(manifest, "$", "version");
            var language = Text(manifest, "$", "language", 64);
            var summary = Text(manifest, "$", "summary", 300);

            var files = Array(manifest, "$", "files", 1, 32).Select((item, index) =>
            {
                var path = $"$.files[{index}]";
                var file = Object(item, path, ["pattern", "language_id"], ["pattern", "language_id"]);
                var pattern = String(file, path, "pattern", 64);
                if (!FilePatternPattern().IsMatch(pattern))
                    throw new LanguagePackManifestException(path + ".pattern", "must be '*.ext' or an exact file name");
                var languageId = String(file, path, "language_id", 32);
                if (!LanguageIdPattern().IsMatch(languageId))
                    throw new LanguagePackManifestException(path + ".language_id", "must be a lower-case LSP language identifier");
                return new LanguagePackFilePattern(pattern, languageId);
            }).ToArray();
            if (files.Select(file => file.Pattern).Distinct(StringComparer.Ordinal).Count() != files.Length)
                throw new LanguagePackManifestException("$.files", "patterns must be unique");

            var requires = Optional(manifest, "requires") is { } requiresElement
                ? Array(requiresElement, "$.requires", 0, 8).Select((item, index) =>
                {
                    var path = $"$.requires[{index}]";
                    var requirement = Object(item, path, ["name", "path"], ["name", "path"]);
                    var name = Identifier(requirement, path, "name");
                    if (!_tools.Add(name)) throw new LanguagePackManifestException(path + ".name", "is declared twice");
                    return new LanguagePackRequirement(name, AbsolutePath(requirement, path, "path"));
                }).ToArray()
                : [];

            var components = Array(manifest, "$", "components", 1, 8).Select((item, index) =>
                Component(item, $"$.components[{index}]")).ToArray();

            var server = Server(Property(manifest, "language_server"), "$.language_server", linter: false);
            var linters = Optional(manifest, "linters") is { } lintersElement
                ? Array(lintersElement, "$.linters", 0, 2).Select((item, index) =>
                    Server(item, $"$.linters[{index}]", linter: true)).ToArray()
                : [];
            var serverIds = new HashSet<string>(StringComparer.Ordinal) { server.Id };
            foreach (var (linter, index) in linters.Select((linter, index) => (linter, index)))
                if (!serverIds.Add(linter.Id))
                    throw new LanguagePackManifestException($"$.linters[{index}].id", "must differ from the other servers");
            var formatter = Optional(manifest, "formatter") is { } formatterElement
                ? Formatter(formatterElement, "$.formatter")
                : null;
            var toolchain = Optional(manifest, "toolchain") is { } toolchainElement
                ? Toolchain(toolchainElement, "$.toolchain")
                : new LanguagePackToolchain([], new Dictionary<string, string>());
            var ignores = Optional(manifest, "default_ignores") is { } ignoresElement
                ? Array(ignoresElement, "$.default_ignores", 0, 32).Select((item, index) =>
                {
                    var path = $"$.default_ignores[{index}]";
                    var value = Scalar(item, path, 128);
                    if (value.Length == 0 || value.Any(char.IsControl) || value.StartsWith('#') || value.StartsWith('!'))
                        throw new LanguagePackManifestException(path, "must be one nonempty gitignore pattern without comments or negation");
                    return value;
                }).ToArray()
                : [];
            var notes = Optional(manifest, "notes") is { } notesElement ? Scalar(notesElement, "$.notes", 2000) : "";
            if (!TextBounds.IsPersistable(notes))
                throw new LanguagePackManifestException("$.notes", "contains invalid text");
            var checks = Optional(manifest, "project_checks") is { } checksElement
                ? Array(checksElement, "$.project_checks", 0, 2).Select((item, index) =>
                    ProjectCheck(item, $"$.project_checks[{index}]", files)).ToArray()
                : [];
            if (checks.Select(check => check.Id).Distinct(StringComparer.Ordinal).Count() != checks.Length)
                throw new LanguagePackManifestException("$.project_checks", "check ids must be unique");
            return new LanguagePackManifest(id, version, language, summary, files, requires, components, server,
                linters, formatter, toolchain, ignores, notes, sha256)
            {
                ProjectChecks = checks
            };
        }

        private LanguagePackProjectCheck ProjectCheck(JsonElement element, string path, IReadOnlyList<LanguagePackFilePattern> packFiles)
        {
            var check = Object(element, path, ["id", "name", "command", "args", "file_args", "environment", "output",
                "timeout_seconds", "when_files", "scope", "files", "requires_paths", "config_files", "default_args", "compile_database"],
                ["id", "name", "command", "output", "timeout_seconds", "scope"]);
            var id = Identifier(check, path, "id");
            // The project-diagnostics view files the language servers' own findings under this id.
            if (id == ReservedCheckId)
                throw new LanguagePackManifestException(path + ".id", $"\"{ReservedCheckId}\" is reserved");
            var name = Text(check, path, "name", 64);
            var command = Command(check, path);
            var scope = String(check, path, "scope", 16) switch
            {
                "project" => LanguagePackCheckScope.Project,
                "files" => LanguagePackCheckScope.Files,
                _ => throw new LanguagePackManifestException(path + ".scope", "must be \"project\" or \"files\"")
            };
            var args = CheckArguments(check, path, "args", scope);
            string[]? fileArgs = null;
            if (Optional(check, "file_args") is not null)
            {
                if (scope != LanguagePackCheckScope.Files)
                    throw new LanguagePackManifestException(path + ".file_args", "is valid only for a \"files\" scope check");
                fileArgs = CheckArguments(check, path, "file_args", scope);
            }
            if (scope == LanguagePackCheckScope.Files && !(fileArgs ?? args).Contains(FilesPlaceholder, StringComparer.Ordinal))
                throw new LanguagePackManifestException(path + (fileArgs is null ? ".args" : ".file_args"),
                    "a \"files\" scope check must pass ${files} as one whole argument");
            var environment = Environment(check, path, "environment", allowRoot: true, allowScratch: true);
            var output = String(check, path, "output", 32);
            if (!LanguagePackCheckOutputs.Names.Contains(output, StringComparer.Ordinal))
                throw new LanguagePackManifestException(path + ".output",
                    "must be one of " + string.Join(", ", LanguagePackCheckOutputs.Names));
            var timeout = (int)Integer(check, path, "timeout_seconds", 1, 600);
            var markers = Optional(check, "when_files") is { } markersElement
                ? WhenFiles(markersElement, path + ".when_files")
                : [];
            var patterns = packFiles;
            if (Optional(check, "files") is { } filesElement)
            {
                patterns = Array(filesElement, path + ".files", 1, 32).Select((item, index) =>
                {
                    var itemPath = $"{path}.files[{index}]";
                    var pattern = Scalar(item, itemPath, 64);
                    if (!FilePatternPattern().IsMatch(pattern))
                        throw new LanguagePackManifestException(itemPath, "must be '*.ext' or an exact file name");
                    return new LanguagePackFilePattern(pattern, "");
                }).ToArray();
                if (patterns.Select(pattern => pattern.Pattern).Distinct(StringComparer.Ordinal).Count() != patterns.Count)
                    throw new LanguagePackManifestException(path + ".files", "patterns must be unique");
            }
            var required = Optional(check, "requires_paths") is { } requiredElement
                ? Array(requiredElement, path + ".requires_paths", 0, 8).Select((item, index) =>
                {
                    var value = Scalar(item, $"{path}.requires_paths[{index}]", 256);
                    if (!IsSafeRelativePath(value, 256))
                        throw new LanguagePackManifestException($"{path}.requires_paths[{index}]", "must be a safe root-relative path");
                    return value;
                }).ToArray()
                : [];
            var configFiles = Optional(check, "config_files") is { } configElement
                ? WhenFiles(configElement, path + ".config_files")
                : [];
            var defaults = CheckArguments(check, path, "default_args", LanguagePackCheckScope.Project);
            // Defaults apply only to projects without their own configuration, so they need config_files;
            // config_files alone still mark the files whose change re-checks the whole root.
            if (defaults.Length > 0 && configFiles.Length == 0)
                throw new LanguagePackManifestException(path + ".config_files", "default_args need config_files");
            var compileDatabase = Optional(check, "compile_database") is { } flag && (flag.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new LanguagePackManifestException(path + ".compile_database", "must be true or false")
            });
            // The execution container writes each run's database to ${scratch}/compile-database and maps the gcc
            // parser's relative paths by its entry directory (LanguagePackCompileDatabase).
            if (compileDatabase && (scope != LanguagePackCheckScope.Files || output != LanguagePackCheckOutputs.Gcc
                                    || !args.Contains(LanguagePackCompileDatabase.Argument, StringComparer.Ordinal)
                                    || fileArgs?.Contains(LanguagePackCompileDatabase.Argument, StringComparer.Ordinal) == false))
                throw new LanguagePackManifestException(path + ".compile_database",
                    $"needs a \"files\" scope gcc check that passes {LanguagePackCompileDatabase.Argument} as a whole argument of args and file_args");
            return new LanguagePackProjectCheck(id, name, command, args, fileArgs, environment, output, timeout, markers, scope,
                patterns.Select(pattern => pattern.Pattern).ToArray(), required)
            {
                ConfigFiles = configFiles,
                DefaultArgs = defaults,
                CompileDatabase = compileDatabase
            };
        }

        private string[] CheckArguments(Dictionary<string, JsonElement> owner, string path, string name, LanguagePackCheckScope scope) =>
            Optional(owner, name) is { } element
                ? Array(element, path + "." + name, 0, 64).Select((item, index) =>
                {
                    var itemPath = $"{path}.{name}[{index}]";
                    var value = Scalar(item, itemPath, 1024);
                    if (value.Contains(FilesPlaceholder, StringComparison.Ordinal)
                        && (value != FilesPlaceholder || scope != LanguagePackCheckScope.Files))
                        throw new LanguagePackManifestException(itemPath, "${files} must be a whole argument of a \"files\" scope check");
                    ValidatePlaceholders(value.Replace(FilesPlaceholder, "", StringComparison.Ordinal), itemPath,
                        allowFile: false, allowRoot: true, allowScratch: true);
                    return value;
                }).ToArray()
                : [];

        private static string[] WhenFiles(JsonElement element, string path)
        {
            var markers = Array(element, path, 1, 16).Select((item, index) =>
            {
                var value = Scalar(item, $"{path}[{index}]", 64);
                if (!MarkerPattern().IsMatch(value))
                    throw new LanguagePackManifestException($"{path}[{index}]",
                        "must be a file name at the root, optionally with '*' wildcards");
                return value;
            }).ToArray();
            if (markers.Distinct(StringComparer.Ordinal).Count() != markers.Length)
                throw new LanguagePackManifestException(path, "markers must be unique");
            return markers;
        }

        private LanguagePackComponent Component(JsonElement element, string path)
        {
            var component = Object(element, path, ["id", "name", "version", "licence", "licence_url", "artifact", "executables"],
                ["id", "name", "version", "licence", "licence_url", "artifact"]);
            var id = Identifier(component, path, "id");
            if (!_components.Add(id)) throw new LanguagePackManifestException(path + ".id", "is declared twice");
            var name = Text(component, path, "name", 64);
            var version = VersionText(component, path, "version");
            var licence = String(component, path, "licence", 128);
            if (!LicencePattern().IsMatch(licence))
                throw new LanguagePackManifestException(path + ".licence", "must be an SPDX licence expression");
            var licenceUrl = HttpsUrl(component, path, "licence_url");
            var artifactPath = path + ".artifact";
            var artifact = Object(Property(component, "artifact"), artifactPath,
                ["url", "bytes", "sha256", "archive", "strip_prefix", "max_unpacked_bytes", "max_entries"],
                ["url", "bytes", "sha256", "archive", "max_unpacked_bytes", "max_entries"]);
            var url = HttpsUrl(artifact, artifactPath, "url");
            var bytes = Integer(artifact, artifactPath, "bytes", 1, MaximumArtifactBytes);
            var digest = String(artifact, artifactPath, "sha256", 64);
            if (digest.Length != 64 || !digest.All(character => char.IsAsciiDigit(character) || character is >= 'a' and <= 'f'))
                throw new LanguagePackManifestException(artifactPath + ".sha256", "must be 64 lower-case hexadecimal digits");
            var archive = String(artifact, artifactPath, "archive", 16) switch
            {
                "zip" => LanguagePackArchiveKind.Zip,
                "tar.gz" => LanguagePackArchiveKind.TarGzip,
                _ => throw new LanguagePackManifestException(artifactPath + ".archive", "must be \"zip\" or \"tar.gz\"")
            };
            var strip = Optional(artifact, "strip_prefix") is { } stripElement ? Scalar(stripElement, artifactPath + ".strip_prefix", 256) : "";
            if (strip.Length > 0 && (!strip.EndsWith('/') || !IsSafeRelativePath(strip[..^1])))
                throw new LanguagePackManifestException(artifactPath + ".strip_prefix", "must be a safe relative directory ending in '/'");
            var unpacked = Integer(artifact, artifactPath, "max_unpacked_bytes", 1, MaximumUnpackedBytes);
            var entries = (int)Integer(artifact, artifactPath, "max_entries", 1, MaximumEntries);
            var executables = Optional(component, "executables") is { } executablesElement
                ? Array(executablesElement, path + ".executables", 0, 64).Select((item, index) =>
                {
                    var value = Scalar(item, $"{path}.executables[{index}]", 512);
                    if (!IsSafeRelativePath(value))
                        throw new LanguagePackManifestException($"{path}.executables[{index}]", "must be a safe relative path");
                    return value;
                }).ToArray()
                : [];
            return new LanguagePackComponent(id, name, version, licence, licenceUrl,
                new LanguagePackArtifact(url, bytes, digest, archive, strip, unpacked, entries), executables);
        }

        private LanguagePackServer Server(JsonElement element, string path, bool linter)
        {
            string[] allowed = ["id", "command", "args", "environment", "initialization_options", "settings",
                "memory_limit_mib", "startup_timeout_seconds", linter ? "when_files" : "idle_timeout_minutes"];
            var server = Object(element, path, allowed, ["id", "command", "memory_limit_mib", "startup_timeout_seconds"]);
            var id = Identifier(server, path, "id");
            var command = Command(server, path);
            var args = Arguments(server, path, allowFile: false, allowRoot: true);
            var environment = Environment(server, path, "environment");
            var initialization = JsonObjectValue(server, path, "initialization_options");
            var settings = JsonObjectValue(server, path, "settings");
            var memory = (int)Integer(server, path, "memory_limit_mib", 64, 4096);
            var startup = (int)Integer(server, path, "startup_timeout_seconds", 1, 120);
            var markers = Optional(server, "when_files") is { } markersElement ? WhenFiles(markersElement, path + ".when_files") : [];
            int? idle = Optional(server, "idle_timeout_minutes") is not null
                ? (int)Integer(server, path, "idle_timeout_minutes", 1, 240)
                : null;
            return new LanguagePackServer(id, command, args, environment, initialization, settings, memory, startup)
            {
                WhenFiles = markers,
                IdleTimeoutMinutes = idle
            };
        }

        private LanguagePackFormatter Formatter(JsonElement element, string path)
        {
            var formatter = Object(element, path, ["id", "command", "args", "environment", "mode", "timeout_seconds"],
                ["id", "command", "mode", "timeout_seconds"]);
            var id = Identifier(formatter, path, "id");
            var command = Command(formatter, path);
            var args = Arguments(formatter, path, allowFile: true, allowRoot: true);
            var environment = Environment(formatter, path, "environment");
            var mode = String(formatter, path, "mode", 16) switch
            {
                "stdin" => LanguagePackFormatterMode.Stdin,
                "in_place" => LanguagePackFormatterMode.InPlace,
                _ => throw new LanguagePackManifestException(path + ".mode", "must be \"stdin\" or \"in_place\"")
            };
            if (mode == LanguagePackFormatterMode.InPlace && !args.Any(argument => argument.Contains("${file}", StringComparison.Ordinal)))
                throw new LanguagePackManifestException(path + ".args", "an in_place formatter must name ${file}");
            var timeout = (int)Integer(formatter, path, "timeout_seconds", 1, 60);
            return new LanguagePackFormatter(id, command, args, environment, mode, timeout);
        }

        private LanguagePackToolchain Toolchain(JsonElement element, string path)
        {
            var toolchain = Object(element, path, ["path", "environment"], []);
            var directories = Optional(toolchain, "path") is { } pathElement
                ? Array(pathElement, path + ".path", 0, 8).Select((item, index) =>
                {
                    var itemPath = $"{path}.path[{index}]";
                    var value = Scalar(item, itemPath, 512);
                    ValidatePlaceholders(value, itemPath, allowFile: false, allowRoot: false);
                    var match = PlaceholderPattern().Match(value);
                    var remainder = match.Success ? value[match.Length..] : "";
                    if (!match.Success || match.Index != 0 || match.Groups["kind"].Value != "component"
                        || remainder.Length > 0 && (!remainder.StartsWith('/') || !IsSafeRelativePath(remainder[1..])))
                        throw new LanguagePackManifestException(itemPath, "must be a directory inside a component (${component:ID}[/...])");
                    return value;
                }).ToArray()
                : [];
            return new LanguagePackToolchain(directories, Environment(toolchain, path, "environment", allowRoot: false));
        }

        private string Command(Dictionary<string, JsonElement> owner, string path)
        {
            var command = String(owner, path, "command", 512);
            ValidatePlaceholders(command, path + ".command", allowFile: false, allowRoot: false);
            var match = PlaceholderPattern().Match(command);
            if (!match.Success || match.Index != 0 || match.Groups["kind"].Value is not ("component" or "tool"))
                throw new LanguagePackManifestException(path + ".command", "must start with ${component:ID}/ or be ${tool:NAME}");
            var remainder = command[match.Length..];
            var valid = match.Groups["kind"].Value == "tool"
                ? remainder.Length == 0
                : remainder.StartsWith('/') && IsSafeRelativePath(remainder[1..]);
            if (!valid)
                throw new LanguagePackManifestException(path + ".command", "must be ${tool:NAME} or ${component:ID}/relative/executable");
            return command;
        }

        private string[] Arguments(Dictionary<string, JsonElement> owner, string path, bool allowFile, bool allowRoot) =>
            Optional(owner, "args") is { } element
                ? Array(element, path + ".args", 0, 64).Select((item, index) =>
                {
                    var itemPath = $"{path}.args[{index}]";
                    var value = Scalar(item, itemPath, 1024);
                    ValidatePlaceholders(value, itemPath, allowFile, allowRoot);
                    return value;
                }).ToArray()
                : [];

        private Dictionary<string, string> Environment(Dictionary<string, JsonElement> owner, string path, string name,
            bool allowRoot = true, bool allowScratch = false)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Optional(owner, name) is not { } element) return result;
            var itemPath = path + "." + name;
            if (element.ValueKind != JsonValueKind.Object)
                throw new LanguagePackManifestException(itemPath, "must be an object");
            foreach (var property in element.EnumerateObject())
            {
                var variable = property.Name;
                if (!EnvironmentNamePattern().IsMatch(variable) || ReservedEnvironment.Contains(variable)
                    || variable.StartsWith("LD_", StringComparison.Ordinal))
                    throw new LanguagePackManifestException(itemPath + "." + variable, "is not an allowed environment variable name");
                if (result.ContainsKey(variable))
                    throw new LanguagePackManifestException(itemPath + "." + variable, "is declared twice");
                var value = Scalar(property.Value, itemPath + "." + variable, 1024);
                ValidatePlaceholders(value, itemPath + "." + variable, allowFile: false, allowRoot, allowScratch);
                result[variable] = value;
            }
            if (result.Count > 32) throw new LanguagePackManifestException(itemPath, "declares more than 32 variables");
            return result;
        }

        private JsonObject? JsonObjectValue(Dictionary<string, JsonElement> owner, string path, string name)
        {
            if (Optional(owner, name) is not { } element) return null;
            if (element.ValueKind != JsonValueKind.Object)
                throw new LanguagePackManifestException(path + "." + name, "must be an object");
            var raw = element.GetRawText();
            if (Encoding.UTF8.GetByteCount(raw) > 16_384)
                throw new LanguagePackManifestException(path + "." + name, "exceeds 16 KiB");
            RejectDuplicateProperties(element, path + "." + name);
            var node = (JsonObject)JsonNode.Parse(raw)!;
            ValidateJsonStrings(node, path + "." + name);
            return node;
        }

        private void ValidateJsonStrings(JsonNode? node, string path)
        {
            switch (node)
            {
                case JsonObject item:
                    foreach (var property in item) ValidateJsonStrings(property.Value, path + "." + property.Key);
                    break;
                case JsonArray items:
                    for (var index = 0; index < items.Count; index++) ValidateJsonStrings(items[index], $"{path}[{index}]");
                    break;
                case JsonValue scalar when scalar.TryGetValue<string>(out var text):
                    ValidatePlaceholders(text, path, allowFile: false, allowRoot: true);
                    break;
            }
        }

        private void ValidatePlaceholders(string value, string path, bool allowFile, bool allowRoot, bool allowScratch = false)
        {
            var matches = PlaceholderPattern().Matches(value);
            var remainder = PlaceholderPattern().Replace(value, "");
            if (remainder.Contains("${", StringComparison.Ordinal))
                throw new LanguagePackManifestException(path, "contains an unknown or malformed ${...} placeholder");
            foreach (Match match in matches)
            {
                var kind = match.Groups["kind"].Value;
                var name = match.Groups["name"].Success ? match.Groups["name"].Value : null;
                var valid = kind switch
                {
                    "component" => name is not null && _components.Contains(name),
                    "tool" => name is not null && _tools.Contains(name),
                    "pack" => name is null,
                    "root" => name is null && allowRoot,
                    "file" => name is null && allowFile,
                    "scratch" => name is null && allowScratch,
                    _ => false
                };
                if (!valid)
                    throw new LanguagePackManifestException(path, $"placeholder {match.Value} is not declared or not allowed here");
            }
        }
    }

    internal static bool IsSafeRelativePath(string value, int maximumLength = 512) =>
        value.Length > 0 && value.Length <= maximumLength && value[0] != '/' && !value.EndsWith('/') && TextBounds.IsPersistable(value)
        && !value.Contains('\\') && !value.Any(char.IsControl)
        && value.Split('/').All(segment => segment.Length is > 0 and <= 255 && segment is not ("." or ".."));

    private static Dictionary<string, JsonElement> Object(JsonElement element, string path,
        IReadOnlyCollection<string> allowed, IReadOnlyCollection<string> required)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new LanguagePackManifestException(path, "must be an object");
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
                throw new LanguagePackManifestException(path + "." + property.Name,
                    "is not a supported property (supported: " + string.Join(", ", allowed) + ")");
            if (!properties.TryAdd(property.Name, property.Value))
                throw new LanguagePackManifestException(path + "." + property.Name, "is declared twice");
        }
        foreach (var name in required)
            if (!properties.ContainsKey(name))
                throw new LanguagePackManifestException(path + "." + name, "is required");
        return properties;
    }

    private static void RejectDuplicateProperties(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new LanguagePackManifestException(path + "." + property.Name, "is declared twice");
                RejectDuplicateProperties(property.Value, path + "." + property.Name);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in element.EnumerateArray()) RejectDuplicateProperties(item, $"{path}[{index++}]");
        }
    }

    private static JsonElement Property(Dictionary<string, JsonElement> owner, string name) => owner[name];

    private static JsonElement? Optional(Dictionary<string, JsonElement> owner, string name) =>
        owner.TryGetValue(name, out var value) ? value : null;

    private static JsonElement[] Array(JsonElement element, string path, int minimum, int maximum)
    {
        if (element.ValueKind != JsonValueKind.Array)
            throw new LanguagePackManifestException(path, "must be an array");
        var items = element.EnumerateArray().ToArray();
        if (items.Length < minimum || items.Length > maximum)
            throw new LanguagePackManifestException(path, $"must have {minimum}–{maximum} items");
        return items;
    }

    private static JsonElement[] Array(Dictionary<string, JsonElement> owner, string path, string name, int minimum, int maximum) =>
        Array(owner[name], path + "." + name, minimum, maximum);

    private static string Scalar(JsonElement element, string path, int maximum)
    {
        if (element.ValueKind != JsonValueKind.String)
            throw new LanguagePackManifestException(path, "must be a string");
        var value = element.GetString()!;
        if (value.Length > maximum || !TextBounds.IsPersistable(value))
            throw new LanguagePackManifestException(path, $"must be valid text of at most {maximum} characters");
        return value;
    }

    private static string String(Dictionary<string, JsonElement> owner, string path, string name, int maximum) =>
        Scalar(owner[name], path + "." + name, maximum);

    private static string Text(Dictionary<string, JsonElement> owner, string path, string name, int maximum)
    {
        var value = String(owner, path, name, maximum);
        if (value.Trim().Length == 0 || value.Any(char.IsControl))
            throw new LanguagePackManifestException(path + "." + name, "must be nonblank single-line text");
        return value;
    }

    private static string Identifier(Dictionary<string, JsonElement> owner, string path, string name)
    {
        var value = String(owner, path, name, 32);
        if (!IdentifierPattern().IsMatch(value))
            throw new LanguagePackManifestException(path + "." + name, "must match ^[a-z][a-z0-9-]{0,31}$");
        return value;
    }

    private static string VersionText(Dictionary<string, JsonElement> owner, string path, string name)
    {
        var value = String(owner, path, name, 64);
        if (!VersionPattern().IsMatch(value) || value.Contains("..", StringComparison.Ordinal))
            throw new LanguagePackManifestException(path + "." + name, "must be a version of letters, digits and . + _ -");
        return value;
    }

    private static string AbsolutePath(Dictionary<string, JsonElement> owner, string path, string name)
    {
        var value = String(owner, path, name, 512);
        if (value.Length < 2 || value[0] != '/' || !IsSafeRelativePath(value[1..]))
            throw new LanguagePackManifestException(path + "." + name, "must be a canonical absolute path");
        return value;
    }

    private static string HttpsUrl(Dictionary<string, JsonElement> owner, string path, string name)
    {
        var value = String(owner, path, name, 2048);
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            throw new LanguagePackManifestException(path + "." + name, "must be an https URL without credentials or fragment");
        return value;
    }

    private static long Integer(Dictionary<string, JsonElement> owner, string path, string name, long minimum, long maximum)
    {
        var element = owner[name];
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out var value) || value < minimum || value > maximum)
            throw new LanguagePackManifestException(path + "." + name, $"must be an integer from {minimum} to {maximum}");
        return value;
    }
}

internal sealed record LanguagePackFilePattern(string Pattern, string LanguageId)
{
    internal bool Matches(string fileName) => Pattern.StartsWith("*.", StringComparison.Ordinal)
        ? fileName.Length > Pattern.Length - 1 && fileName.EndsWith(Pattern[1..], StringComparison.Ordinal)
        : string.Equals(fileName, Pattern, StringComparison.Ordinal);
}

internal sealed record LanguagePackRequirement(string Name, string Path);

internal enum LanguagePackArchiveKind { Zip, TarGzip }

internal sealed record LanguagePackArtifact(
    string Url, long Bytes, string Sha256, LanguagePackArchiveKind Archive, string StripPrefix,
    long MaximumUnpackedBytes, int MaximumEntries);

internal sealed record LanguagePackComponent(
    string Id, string Name, string Version, string Licence, string LicenceUrl,
    LanguagePackArtifact Artifact, IReadOnlyList<string> Executables);

/// <summary>
/// A language server or a diagnostics-only linter speaking LSP over stdio. A linter with
/// <see cref="WhenFiles"/> starts only in roots holding one of those marker files; the language
/// server's <see cref="IdleTimeoutMinutes"/> (null: the runtime default) is the session's idle grace.
/// </summary>
internal sealed record LanguagePackServer(
    string Id, string Command, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string> Environment,
    JsonObject? InitializationOptions, JsonObject? Settings, int MemoryLimitMiB, int StartupTimeoutSeconds)
{
    internal IReadOnlyList<string> WhenFiles { get; init; } = [];
    internal int? IdleTimeoutMinutes { get; init; }
}

internal enum LanguagePackCheckScope { Project, Files }

/// <summary>
/// An on-demand, project-wide check (docs/language-packs.md#project-checks). <c>project</c> checks
/// always analyse the whole root; <c>files</c> checks accept a file list (<c>${files}</c>): every
/// matching file of the root for a full run (<see cref="Args"/>), or the changed files for a scoped
/// run (<see cref="FileArgs"/>, default <see cref="Args"/>). <see cref="Output"/> names the parser
/// (<see cref="LanguagePackCheckOutputs"/>). <see cref="WhenFiles"/> are root marker names, any of
/// which must exist; <see cref="RequiresPaths"/> must all exist (for example the project's own
/// installed linter). <see cref="ConfigFiles"/> name the check's configuration files: a change to
/// one re-checks the whole root. <see cref="DefaultArgs"/> follow the command only when none of
/// them exists at the root: the pack's defaults for projects without their own configuration,
/// never added to a project's configuration. <see cref="CompileDatabase"/> checks take their files
/// from the root's <c>compile_commands.json</c> and run once per entry directory
/// (<see cref="LanguagePackCompileDatabase"/>).
/// </summary>
internal sealed record LanguagePackProjectCheck(
    string Id, string Name, string Command, IReadOnlyList<string> Args, IReadOnlyList<string>? FileArgs,
    IReadOnlyDictionary<string, string> Environment, string Output, int TimeoutSeconds, IReadOnlyList<string> WhenFiles,
    LanguagePackCheckScope Scope, IReadOnlyList<string> FilePatterns, IReadOnlyList<string> RequiresPaths)
{
    internal IReadOnlyList<string> ConfigFiles { get; init; } = [];
    internal IReadOnlyList<string> DefaultArgs { get; init; } = [];
    internal bool CompileDatabase { get; init; }

    internal bool MatchesFile(string fileName) =>
        FilePatterns.Any(pattern => new LanguagePackFilePattern(pattern, "").Matches(fileName));
}

internal enum LanguagePackFormatterMode { Stdin, InPlace }

internal sealed record LanguagePackFormatter(
    string Id, string Command, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string> Environment,
    LanguagePackFormatterMode Mode, int TimeoutSeconds);

/// <summary>
/// Directories added to command PATH and variables set for commands (exec, PTYs and the pack's
/// own processes) while the pack is installed: toolchain roots and installer settings such as
/// link modes. Variables owned by the execution environment cannot be replaced.
/// </summary>
internal sealed record LanguagePackToolchain(IReadOnlyList<string> Path, IReadOnlyDictionary<string, string> Environment);

internal sealed class LanguagePackManifestException(string path, string problem)
    : FormatException($"Language-pack manifest {path} {problem}.")
{
    internal string JsonPath { get; } = path;
}
