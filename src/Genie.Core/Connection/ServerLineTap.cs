using System.Collections.Generic;

namespace Genie.Core.Connection;

/// <summary>
/// Hands on the game's own lines, byte for byte, at the moment Genie processes
/// each one. <c>--backend</c> uses it to relay the stream to the attached frontend.
///
/// <para>Two properties matter to a relay, and neither the decoded chunks of
/// <see cref="GenieCore.RawXmlStream"/> nor a plain copy of each read has both:</para>
/// <list type="bullet">
///   <item><b>Unchanged bytes.</b> Genie decodes the stream as UTF-8, which
///   turns a byte that is not valid UTF-8 into a replacement character.</item>
///   <item><b>Order.</b> A line is released just before the parser sees it, so
///   what a script or trigger echoes in answer comes after that line, and
///   never in the middle of one.</item>
/// </list>
/// The reads arrive first (<see cref="OnBytes"/>), then the chunks made from them
/// (<see cref="OnChunk"/>). Decoding never adds or drops a line feed, so counting
/// them in the chunks says how many whole byte lines are due.
/// <para>Not thread-safe: both calls come from the connection's publishing
/// thread, in order.</para>
/// </summary>
public sealed class ServerLineTap(Action<byte[]> onLine)
{
    private readonly Queue<byte[]> _lines   = new();
    private readonly List<byte>    _partial = new();

    /// <summary>Forget anything not yet released. A new connection starts here.</summary>
    internal void Reset()
    {
        _lines.Clear();
        _partial.Clear();
    }

    /// <summary>One read from the game socket.</summary>
    internal void OnBytes(ReadOnlySpan<byte> bytes)
    {
        while (bytes.IndexOf((byte)'\n') is var end and >= 0)
        {
            _partial.AddRange(bytes[..(end + 1)]);
            _lines.Enqueue(_partial.ToArray());
            _partial.Clear();
            bytes = bytes[(end + 1)..];
        }
        _partial.AddRange(bytes);
    }

    /// <summary>A decoded chunk is about to be parsed: release the lines that end in it.</summary>
    internal void OnChunk(string chunk)
    {
        foreach (var c in chunk)
            if (c == '\n' && _lines.TryDequeue(out var line))
                onLine(line);
    }
}
