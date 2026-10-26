using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

/// <summary>Outcome codes of the native shim; values are the shim's ABI.</summary>
internal enum BashParseStatus
{
    Ok = 0,
    InvalidArgument = 1,
    SourceTooLarge = 2,
    TimedOut = 3,
    NodeLimit = 4,
    OutOfMemory = 5,
    ParserFailure = 6,
}

internal sealed record BashParseOutcome(BashParseStatus Status, BashSyntaxTree? Tree);

/// <summary>A complete Bash syntax parser (tree-sitter-bash through libharness_bash.so).</summary>
internal interface IBashParser
{
    BashParseOutcome Parse(byte[] source);
}

/// <summary>
/// An immutable copy of one tree-sitter-bash syntax tree: a preorder node array with
/// parent links, symbol/field names and UTF-8 byte ranges into <see cref="Source"/>.
/// It owns no native memory.
/// </summary>
internal sealed class BashSyntaxTree
{
    private readonly int[] _parent;
    private readonly int[] _start;
    private readonly int[] _end;
    private readonly string[] _kind;
    private readonly string?[] _field;
    private readonly byte[] _flags;
    private readonly int[] _firstChild;
    private readonly int[] _nextSibling;

    internal BashSyntaxTree(byte[] source, int[] parent, int[] start, int[] end, string[] kind,
        string?[] field, byte[] flags)
    {
        Source = source;
        _parent = parent;
        _start = start;
        _end = end;
        _kind = kind;
        _field = field;
        _flags = flags;
        _firstChild = new int[parent.Length];
        _nextSibling = new int[parent.Length];
        Array.Fill(_firstChild, -1);
        Array.Fill(_nextSibling, -1);
        var lastChild = new int[parent.Length];
        Array.Fill(lastChild, -1);
        // Preorder guarantees parents precede children and siblings appear in order.
        for (var index = 1; index < parent.Length; index++)
        {
            var owner = parent[index];
            if (owner < 0 || owner >= index)
                throw new InvalidOperationException("Bash parser returned a malformed node order.");
            if (lastChild[owner] < 0) _firstChild[owner] = index;
            else _nextSibling[lastChild[owner]] = index;
            lastChild[owner] = index;
        }
        for (var index = 0; index < parent.Length; index++)
            if (start[index] < 0 || end[index] < start[index] || end[index] > source.Length)
                throw new InvalidOperationException("Bash parser returned a node outside its source.");
    }

    internal const byte NamedFlag = 1;
    internal const byte ErrorFlag = 2;
    internal const byte MissingFlag = 4;
    internal const byte ExtraFlag = 8;

    internal byte[] Source { get; }
    internal int Count => _parent.Length;
    internal int Root => 0;
    internal int Parent(int node) => _parent[node];
    internal string Kind(int node) => _kind[node];
    internal string? Field(int node) => _field[node];
    internal int StartByte(int node) => _start[node];
    internal int EndByte(int node) => _end[node];
    internal bool IsNamed(int node) => (_flags[node] & NamedFlag) != 0;
    internal bool IsError(int node) => (_flags[node] & ErrorFlag) != 0;
    internal bool IsMissing(int node) => (_flags[node] & MissingFlag) != 0;

    internal IEnumerable<int> Children(int node)
    {
        for (var child = _firstChild[node]; child >= 0; child = _nextSibling[child])
            yield return child;
    }

    internal IEnumerable<int> NamedChildren(int node) => Children(node).Where(IsNamed);

    internal int? ChildByField(int node, string field)
    {
        foreach (var child in Children(node))
            if (_field[child] == field) return child;
        return null;
    }

    internal string Text(int node) => Encoding.UTF8.GetString(Source, _start[node], _end[node] - _start[node]);

    internal bool HasSyntaxError(out int errorNode)
    {
        for (var index = 0; index < Count; index++)
        {
            if ((_flags[index] & (ErrorFlag | MissingFlag)) != 0)
            {
                errorNode = index;
                return true;
            }
        }
        errorNode = -1;
        return false;
    }
}

/// <summary>
/// Loads libharness_bash.so (built by scripts/build-bash-parser) once, verifies its ABI
/// and exposes it as an <see cref="IBashParser"/>. A missing or incompatible library
/// leaves <see cref="Parser"/> null with a diagnostic; callers must fail closed.
/// The library stays loaded until this owner is disposed; every native tree holds a
/// reference to the library handle, so unloading never races a parse.
/// </summary>
internal sealed class BashParserLibrary : IDisposable
{
    internal const string FileName = "libharness_bash.so";
    private readonly Lazy<(NativeBashParser? Parser, string? Diagnostic)> _load;

    internal BashParserLibrary(string libraryPath)
    {
        LibraryPath = libraryPath;
        _load = new(() => NativeBashParser.TryLoad(libraryPath), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    internal static BashParserLibrary FromApplicationDirectory() =>
        new(Path.Combine(AppContext.BaseDirectory, FileName));

    internal string LibraryPath { get; }
    internal IBashParser? Parser => _load.Value.Parser;
    internal string? Diagnostic => _load.Value.Diagnostic;

    public void Dispose()
    {
        if (_load.IsValueCreated) _load.Value.Parser?.Dispose();
    }
}

internal sealed unsafe class NativeBashParser : IBashParser, IDisposable
{
    private const int ExpectedAbiVersion = 1;
    internal const int MaxSourceBytes = 1024 * 1024;
    internal const int MaxNodes = 1 << 18;
    internal static readonly TimeSpan ParseTimeout = TimeSpan.FromMilliseconds(500);
    private const ushort ErrorSymbol = 0xFFFF;

    [StructLayout(LayoutKind.Sequential)]
    private struct Node
    {
        internal uint Parent;
        internal uint StartByte;
        internal uint EndByte;
        internal ushort Symbol;
        internal ushort Field;
        internal byte Flags;
        private byte _reserved0;
        private byte _reserved1;
        private byte _reserved2;
    }

    private readonly LibraryHandle _library;
    private readonly delegate* unmanaged<byte*, uint, ulong, uint, IntPtr*, int> _parse;
    private readonly delegate* unmanaged<IntPtr, uint> _nodeCount;
    private readonly delegate* unmanaged<IntPtr, Node*> _nodes;
    private readonly delegate* unmanaged<IntPtr, void> _free;
    private readonly string[] _symbols;
    private readonly string?[] _fields;

    private NativeBashParser(LibraryHandle library, string[] symbols, string?[] fields,
        delegate* unmanaged<byte*, uint, ulong, uint, IntPtr*, int> parse,
        delegate* unmanaged<IntPtr, uint> nodeCount,
        delegate* unmanaged<IntPtr, Node*> nodes,
        delegate* unmanaged<IntPtr, void> free)
    {
        _library = library;
        _symbols = symbols;
        _fields = fields;
        _parse = parse;
        _nodeCount = nodeCount;
        _nodes = nodes;
        _free = free;
    }

    internal static (NativeBashParser? Parser, string? Diagnostic) TryLoad(string path)
    {
        if (sizeof(Node) != 20)
            return (null, "The Bash parser node layout does not match the native shim.");
        if (!NativeLibrary.TryLoad(path, out var raw))
            return (null, $"The Bash parser library '{path}' could not be loaded. Build it with "
                + "scripts/build-bash-parser (the server image ships it in /app).");
        var library = new LibraryHandle(raw);
        try
        {
            var abi = (delegate* unmanaged<int>)Export(library, "harness_bash_abi_version");
            if (abi() != ExpectedAbiVersion)
                return Fail(library, $"The Bash parser library '{path}' has ABI {abi()}; this server requires {ExpectedAbiVersion}.");
            var maximumSource = ((delegate* unmanaged<uint>)Export(library, "harness_bash_max_source_bytes"))();
            if (maximumSource < MaxSourceBytes)
                return Fail(library, $"The Bash parser library '{path}' accepts only {maximumSource} source bytes.");
            var symbolCount = ((delegate* unmanaged<uint>)Export(library, "harness_bash_symbol_count"))();
            var symbolName = (delegate* unmanaged<uint, byte*>)Export(library, "harness_bash_symbol_name");
            var fieldCount = ((delegate* unmanaged<uint>)Export(library, "harness_bash_field_count"))();
            var fieldName = (delegate* unmanaged<uint, byte*>)Export(library, "harness_bash_field_name");
            if (symbolCount is 0 or >= ErrorSymbol || fieldCount >= ushort.MaxValue)
                return Fail(library, $"The Bash parser library '{path}' reported an invalid grammar.");
            var symbols = new string[symbolCount];
            for (uint symbol = 0; symbol < symbolCount; symbol++)
                symbols[symbol] = Marshal.PtrToStringUTF8((IntPtr)symbolName(symbol)) ?? "";
            var fields = new string?[fieldCount + 1];
            for (uint field = 1; field <= fieldCount; field++)
                fields[field] = Marshal.PtrToStringUTF8((IntPtr)fieldName(field));
            return (new NativeBashParser(library, symbols, fields,
                (delegate* unmanaged<byte*, uint, ulong, uint, IntPtr*, int>)Export(library, "harness_bash_parse"),
                (delegate* unmanaged<IntPtr, uint>)Export(library, "harness_bash_tree_node_count"),
                (delegate* unmanaged<IntPtr, Node*>)Export(library, "harness_bash_tree_nodes"),
                (delegate* unmanaged<IntPtr, void>)Export(library, "harness_bash_tree_free")), null);
        }
        catch (EntryPointNotFoundException exception)
        {
            return Fail(library, $"The Bash parser library '{path}' is incomplete: {exception.Message}");
        }

        static (NativeBashParser?, string?) Fail(LibraryHandle library, string diagnostic)
        {
            library.Dispose();
            return (null, diagnostic);
        }
    }

    private static IntPtr Export(LibraryHandle library, string name) =>
        NativeLibrary.GetExport(library.DangerousGetHandle(), name);

    public BashParseOutcome Parse(byte[] source) => Parse(source, ParseTimeout, MaxNodes);

    /// <summary>Parses with explicit bounds (production uses <see cref="ParseTimeout"/> and <see cref="MaxNodes"/>).</summary>
    internal BashParseOutcome Parse(byte[] source, TimeSpan timeout, int maxNodes)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.FromMicroseconds(1));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxNodes);
        if (source.Length > MaxSourceBytes) return new(BashParseStatus.SourceTooLarge, null);
        using var tree = Invoke(source, timeout, maxNodes, out var status);
        if (status != BashParseStatus.Ok) return new(status, null);
        var count = checked((int)_nodeCount(tree.DangerousGetHandle()));
        var nodes = _nodes(tree.DangerousGetHandle());
        if (count == 0 || nodes is null) return new(BashParseStatus.ParserFailure, null);
        var parent = new int[count];
        var start = new int[count];
        var end = new int[count];
        var kind = new string[count];
        var field = new string?[count];
        var flags = new byte[count];
        for (var index = 0; index < count; index++)
        {
            var node = nodes[index];
            parent[index] = node.Parent == uint.MaxValue ? -1 : checked((int)node.Parent);
            start[index] = checked((int)node.StartByte);
            end[index] = checked((int)node.EndByte);
            kind[index] = node.Symbol == ErrorSymbol ? "ERROR"
                : node.Symbol < _symbols.Length ? _symbols[node.Symbol] : throw new InvalidOperationException("Bash parser returned an unknown symbol.");
            field[index] = node.Field < _fields.Length ? _fields[node.Field] : throw new InvalidOperationException("Bash parser returned an unknown field.");
            flags[index] = node.Flags;
        }
        if (parent[0] != -1) return new(BashParseStatus.ParserFailure, null);
        return new(BashParseStatus.Ok, new BashSyntaxTree(source, parent, start, end, kind, field, flags));
    }

    private TreeHandle Invoke(byte[] source, TimeSpan timeout, int maxNodes, out BashParseStatus status)
    {
        var handle = new TreeHandle(_library, _free);
        IntPtr result = IntPtr.Zero;
        fixed (byte* bytes = source)
        {
            // Allocation and handle ownership happen without an intervening managed throw.
            status = (BashParseStatus)_parse(bytes, (uint)source.Length,
                (ulong)Math.Max(1, timeout.Ticks / TimeSpan.TicksPerMicrosecond), (uint)maxNodes, &result);
        }
        if (status == BashParseStatus.Ok && result == IntPtr.Zero) status = BashParseStatus.ParserFailure;
        handle.Adopt(result);
        return handle;
    }

    public void Dispose() => _library.Dispose();

    private sealed class LibraryHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal LibraryHandle(IntPtr handle) : base(ownsHandle: true) => SetHandle(handle);

        protected override bool ReleaseHandle()
        {
            NativeLibrary.Free(handle);
            return true;
        }
    }

    /// <summary>One native tree; holds a reference on the library until released.</summary>
    private sealed class TreeHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private readonly LibraryHandle _library;
        private readonly delegate* unmanaged<IntPtr, void> _free;
        private bool _libraryReferenced;

        internal TreeHandle(LibraryHandle library, delegate* unmanaged<IntPtr, void> free) : base(ownsHandle: true)
        {
            _library = library;
            _free = free;
            _library.DangerousAddRef(ref _libraryReferenced);
        }

        internal void Adopt(IntPtr tree) => SetHandle(tree);

        protected override bool ReleaseHandle()
        {
            if (handle != IntPtr.Zero) _free(handle);
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (_libraryReferenced)
            {
                _libraryReferenced = false;
                _library.DangerousRelease();
            }
        }
    }
}
