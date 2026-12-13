using System.Buffers.Binary;
using Midnight.Demon.Features.Sftp;

namespace Midnight.Demon.Tests;

public class SftpTests
{
    [Theory]
    [InlineData("", "/")]
    [InlineData(".", "/")]
    [InlineData("/", "/")]
    [InlineData("plugins", "/plugins")]
    [InlineData("/a/./b/../c", "/a/c")]
    [InlineData("/../../etc/passwd", "/etc/passwd")]
    [InlineData("..\\..\\x", "/x")]
    [InlineData("//a///b/", "/a/b")]
    public void Normalize_StaysBelowTheVolumeRoot(string path, string expected)
    {
        Assert.Equal(expected, SftpSession.Normalize(path));
    }

    [Fact]
    public void Writer_PrefixesLengthAndType()
    {
        var packet = new SftpWriter(SftpProtocol.Status).UInt32(7).UInt32(SftpProtocol.Ok).String("ok").ToArray();

        Assert.Equal((uint)(packet.Length - 4), BinaryPrimitives.ReadUInt32BigEndian(packet));
        Assert.Equal(SftpProtocol.Status, packet[4]);

        var reader = new SftpReader(packet.AsSpan(5));
        Assert.Equal(7u, reader.ReadUInt32());
        Assert.Equal(SftpProtocol.Ok, reader.ReadUInt32());
        Assert.Equal("ok", reader.ReadString());
        Assert.False(reader.HasMore);
    }

    [Fact]
    public void Reader_RejectsTruncatedStrings()
    {
        var data = new byte[] { 0, 0, 0, 10, (byte)'a' };

        Assert.Throws<SftpBadMessageException>(() =>
        {
            var reader = new SftpReader(data);
            reader.ReadString();
        });
    }

    [Fact]
    public void Attributes_RoundTrip()
    {
        var attributes = new SftpAttributes
        {
            Flags = SftpProtocol.AttrSize | SftpProtocol.AttrPermissions | SftpProtocol.AttrAcModTime,
            Size = 1234,
            Permissions = SftpProtocol.TypeFile | 0x1A4,
            AccessTime = 100,
            ModifyTime = 200
        };

        var packet = new SftpWriter(SftpProtocol.Attrs).Attributes(attributes).ToArray();
        var parsed = new SftpReader(packet.AsSpan(5)).ReadAttributes();

        Assert.Equal(attributes.Flags, parsed.Flags);
        Assert.Equal(1234ul, parsed.Size);
        Assert.Equal(attributes.Permissions, parsed.Permissions);
        Assert.Equal(200u, parsed.ModifyTime);
    }
}
