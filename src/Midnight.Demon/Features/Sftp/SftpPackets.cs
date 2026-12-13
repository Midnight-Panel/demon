using System.Buffers.Binary;
using System.Text;

namespace Midnight.Demon.Features.Sftp;

/// <summary>Packet types, status codes and flags of SFTP version 3 (draft-ietf-secsh-filexfer-02)</summary>
internal static class SftpProtocol
{
    public const uint Version = 3;

    public const byte Init = 1;
    public const byte VersionReply = 2;
    public const byte Open = 3;
    public const byte Close = 4;
    public const byte Read = 5;
    public const byte Write = 6;
    public const byte Lstat = 7;
    public const byte Fstat = 8;
    public const byte Setstat = 9;
    public const byte Fsetstat = 10;
    public const byte Opendir = 11;
    public const byte Readdir = 12;
    public const byte Remove = 13;
    public const byte Mkdir = 14;
    public const byte Rmdir = 15;
    public const byte Realpath = 16;
    public const byte Stat = 17;
    public const byte Rename = 18;
    public const byte Readlink = 19;
    public const byte Symlink = 20;
    public const byte Status = 101;
    public const byte Handle = 102;
    public const byte Data = 103;
    public const byte Name = 104;
    public const byte Attrs = 105;
    public const byte Extended = 200;
    public const byte ExtendedReply = 201;

    public const uint Ok = 0;
    public const uint Eof = 1;
    public const uint NoSuchFile = 2;
    public const uint PermissionDenied = 3;
    public const uint Failure = 4;
    public const uint BadMessage = 5;
    public const uint OpUnsupported = 8;

    public const uint AttrSize = 0x1;
    public const uint AttrUidGid = 0x2;
    public const uint AttrPermissions = 0x4;
    public const uint AttrAcModTime = 0x8;
    public const uint AttrExtended = 0x80000000;

    public const uint OpenRead = 0x1;
    public const uint OpenWrite = 0x2;
    public const uint OpenAppend = 0x4;
    public const uint OpenCreate = 0x8;
    public const uint OpenTruncate = 0x10;
    public const uint OpenExclusive = 0x20;

    public const uint TypeDirectory = 0x4000;
    public const uint TypeFile = 0x8000;
    public const uint TypeLink = 0xA000;

    public const string PosixRename = "posix-rename@openssh.com";
}

/// <summary>Thrown for malformed packets, the session answers with SSH_FX_BAD_MESSAGE</summary>
internal sealed class SftpBadMessageException(string message) : Exception(message);

/// <summary>Reads the fields of one packet (big endian, strings with uint32 length prefix)</summary>
internal ref struct SftpReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _position;

    public SftpReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _position = 0;
    }

    public bool HasMore => _position < _data.Length;

    public byte ReadByte()
    {
        Ensure(1);
        return _data[_position++];
    }

    public uint ReadUInt32()
    {
        Ensure(4);
        var value = BinaryPrimitives.ReadUInt32BigEndian(_data[_position..]);
        _position += 4;
        return value;
    }

    public ulong ReadUInt64()
    {
        Ensure(8);
        var value = BinaryPrimitives.ReadUInt64BigEndian(_data[_position..]);
        _position += 8;
        return value;
    }

    public ReadOnlySpan<byte> ReadBytes()
    {
        var length = ReadUInt32();

        if (length > int.MaxValue)
            throw new SftpBadMessageException("String too long");

        Ensure((int)length);
        var value = _data.Slice(_position, (int)length);
        _position += (int)length;
        return value;
    }

    public string ReadString() => Encoding.UTF8.GetString(ReadBytes());

    public SftpAttributes ReadAttributes()
    {
        var attributes = new SftpAttributes { Flags = ReadUInt32() };

        if ((attributes.Flags & SftpProtocol.AttrSize) != 0)
            attributes.Size = ReadUInt64();

        if ((attributes.Flags & SftpProtocol.AttrUidGid) != 0)
        {
            ReadUInt32();
            ReadUInt32();
        }

        if ((attributes.Flags & SftpProtocol.AttrPermissions) != 0)
            attributes.Permissions = ReadUInt32();

        if ((attributes.Flags & SftpProtocol.AttrAcModTime) != 0)
        {
            attributes.AccessTime = ReadUInt32();
            attributes.ModifyTime = ReadUInt32();
        }

        if ((attributes.Flags & SftpProtocol.AttrExtended) != 0)
        {
            var count = ReadUInt32();

            for (var i = 0; i < count; i++)
            {
                ReadBytes();
                ReadBytes();
            }
        }

        return attributes;
    }

    private void Ensure(int count)
    {
        if (count < 0 || _position + count > _data.Length)
            throw new SftpBadMessageException("Packet too short");
    }
}

/// <summary>Builds one response packet: length and type are filled in by <see cref="ToArray"/></summary>
internal sealed class SftpWriter
{
    private readonly MemoryStream _buffer = new();

    public SftpWriter(byte type)
    {
        _buffer.Write([0, 0, 0, 0, type]);
    }

    public SftpWriter UInt32(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        _buffer.Write(bytes);
        return this;
    }

    public SftpWriter UInt64(ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        _buffer.Write(bytes);
        return this;
    }

    public SftpWriter Bytes(ReadOnlySpan<byte> value)
    {
        UInt32((uint)value.Length);
        _buffer.Write(value);
        return this;
    }

    public SftpWriter String(string value) => Bytes(Encoding.UTF8.GetBytes(value));

    public SftpWriter Attributes(SftpAttributes attributes)
    {
        UInt32(attributes.Flags & ~(SftpProtocol.AttrExtended | SftpProtocol.AttrUidGid));

        if ((attributes.Flags & SftpProtocol.AttrSize) != 0)
            UInt64(attributes.Size);

        if ((attributes.Flags & SftpProtocol.AttrPermissions) != 0)
            UInt32(attributes.Permissions);

        if ((attributes.Flags & SftpProtocol.AttrAcModTime) != 0)
        {
            UInt32(attributes.AccessTime);
            UInt32(attributes.ModifyTime);
        }

        return this;
    }

    public byte[] ToArray()
    {
        var bytes = _buffer.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)(bytes.Length - 4));
        return bytes;
    }
}

/// <summary>File attributes of SFTP v3, only the fields in <see cref="Flags"/> are meaningful</summary>
internal sealed class SftpAttributes
{
    public uint Flags { get; set; }
    public ulong Size { get; set; }
    public uint Permissions { get; set; }
    public uint AccessTime { get; set; }
    public uint ModifyTime { get; set; }
}
