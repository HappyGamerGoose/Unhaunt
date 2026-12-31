using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cleaner.Core;

namespace Cleaner.Executor;

public enum HelperOp { Check, Go, Undo, Empty, Bye }

/// <summary>One thing in the Recycle Bin that the helper put there.</summary>
public sealed record HelperPlace(string Path, string? BinPath);

/// <summary>
/// Everything the app can say to the administrator helper. It names one thing and a reason. It cannot say "do it anyway",
/// give a command, or tell the helper what the checks found: the helper looks for itself.
/// </summary>
public sealed record HelperAsk
{
    public required HelperOp Op { get; init; }
    public ItemKind Kind { get; init; }
    public string Path { get; init; } = "";
    public string? ValueName { get; init; }
    /// <summary>For entries that share a place, such as the parts of PATH: what the entry says.</summary>
    public string? Command { get; init; }
    public Reason Reason { get; init; }
    public WindowsJobId? Job { get; init; }
    public string? RuleId { get; init; }
    public IReadOnlyList<FileEntry> Members { get; init; } = [];
    /// <summary>The copy that stays, or the folder with the unpacked files.</summary>
    public string? Companion { get; init; }
    /// <summary>Its app was uninstalled while Unhaunt was open, so the wait of 7 days does not hold.</summary>
    public bool JustRemoved { get; init; }
    public int Ticket { get; init; }
    public string? Receipt { get; init; }
    /// <summary>For undo and for emptying the bin: which parts of the receipt, and where they lie now.</summary>
    public IReadOnlyList<HelperPlace> Places { get; init; } = [];
}

public sealed record HelperPiece(FileEntry Entry, long Size, string? Seal);

public sealed record HelperAnswer
{
    public bool Ok { get; init; }
    public string? Why { get; init; }
    public int Ticket { get; init; }
    public string? Receipt { get; init; }
    /// <summary>What the helper will do with it.</summary>
    public Disposal Disposal { get; init; }
    /// <summary>What will go to the Recycle Bin or be deleted, for the journal.</summary>
    public IReadOnlyList<HelperPiece> Pieces { get; init; } = [];
    public IReadOnlyList<HandResult> Results { get; init; } = [];

    public static HelperAnswer No(string why) => new() { Why = why };
}

public interface IHelper : IDisposable
{
    HelperAnswer Ask(HelperAsk ask);
}

/// <summary>Length first, then JSON. Anything unexpected in it ends the conversation.</summary>
public static class Wire
{
    /// <summary>What the helper accepts. Its answers may be larger, because they come from the trusted side.</summary>
    public const int LongestAsk = 32 << 20, LongestAnswer = 256 << 20;

    public static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter(null, allowIntegerValues: false) }, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, IgnoreReadOnlyProperties = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, MaxDepth = 8, RespectNullableAnnotations = true,
    };

    public static void Send<T>(Stream s, T message)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        var all = new byte[body.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(all, body.Length);
        body.CopyTo(all, 4);
        s.Write(all);
        s.Flush();
    }

    /// <summary>Null when the other side has closed the line properly.</summary>
    public static async Task<T?> Receive<T>(Stream s, int longest, CancellationToken stop) where T : class
    {
        var head = new byte[4];
        var got = await s.ReadAtLeastAsync(head, 4, false, stop).ConfigureAwait(false);
        if (got == 0) return null;
        if (got < 4 || BinaryPrimitives.ReadInt32LittleEndian(head) is var size && (size <= 0 || size > longest)) throw new InvalidDataException("A message of an impossible length");
        // Grows with what really arrives, so that a large number alone costs no memory.
        using var body = new MemoryStream();
        var part = new byte[Math.Min(size, 1 << 16)];
        while (body.Length < size)
        {
            var n = await s.ReadAsync(part.AsMemory(0, (int)Math.Min(part.Length, size - body.Length)), stop).ConfigureAwait(false);
            if (n == 0) throw new InvalidDataException("The line went dead in the middle of a message");
            body.Write(part, 0, n);
        }
        try { return JsonSerializer.Deserialize<T>(body.GetBuffer().AsSpan(0, size), Json) ?? throw new InvalidDataException("An empty message"); }
        catch (Exception x) when (x is JsonException or NotSupportedException or ArgumentException or FormatException) { throw new InvalidDataException("A message that is not understood"); }
    }
}
