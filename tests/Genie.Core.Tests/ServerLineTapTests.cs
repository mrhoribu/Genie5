using System.Collections.Generic;
using System.Text;
using Genie.Core.Connection;
using Xunit;

namespace Genie.Core.Tests;

public class ServerLineTapTests
{
    private readonly List<string> _out = new();
    private readonly ServerLineTap _tap;
    public ServerLineTapTests() => _tap = new ServerLineTap(b => _out.Add(Encoding.Latin1.GetString(b)));

    [Fact]
    public void A_line_is_released_by_the_chunk_that_ends_it_not_before()
    {
        _tap.OnBytes("<b>one</b>\r\ntwo\r\n"u8);
        Assert.Empty(_out);
        _tap.OnChunk("<b>");
        _tap.OnChunk("one</b>");
        Assert.Empty(_out);
        _tap.OnChunk("\r\n");
        Assert.Equal(["<b>one</b>\r\n"], _out);
        _tap.OnChunk("two\r\n");
        Assert.Equal(2, _out.Count);
    }

    [Fact]
    public void A_line_split_over_reads_comes_out_whole()
    {
        _tap.OnBytes("hel"u8);
        _tap.OnBytes("lo\r"u8);
        _tap.OnBytes("\nrest"u8);
        _tap.OnChunk("hello\r\n");
        Assert.Equal(["hello\r\n"], _out);
    }

    [Fact]
    public void Bytes_that_are_not_utf8_are_not_changed()
    {
        byte[] line = [(byte)'i', (byte)'t', 0x92, (byte)'s', (byte)'\n'];
        _tap.OnBytes(line);
        _tap.OnChunk(Encoding.UTF8.GetString(line));
        Assert.Equal("it\u0092s\n", Assert.Single(_out));
    }

    [Fact]
    public void One_chunk_can_end_several_lines_and_reset_forgets_the_rest()
    {
        _tap.OnBytes("<a\nb>\nleft"u8);
        _tap.OnChunk("<a\nb>\n");
        Assert.Equal(["<a\n", "b>\n"], _out);
        _tap.Reset();
        _tap.OnBytes("new\n"u8);
        _tap.OnChunk("new\n");
        Assert.Equal("new\n", _out[2]);
    }
}
