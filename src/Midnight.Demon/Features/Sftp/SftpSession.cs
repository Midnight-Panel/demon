using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Midnight.Demon.Features.Servers;
using Midnight.Demon.Features.Servers.Files;
using Midnight.Shared;
using Midnight.Shared.Http.Servers;

namespace Midnight.Demon.Features.Sftp;

/// <summary>The panel user behind an SFTP connection and their permissions on the server (fixed at login)</summary>
public sealed record SftpUser(Guid ServerUuid, int UserId, IReadOnlyList<string> Permissions)
{
    public bool Has(string permission) => ServerPermissions.Has(Permissions, permission);
}

/// <summary>
/// One SFTP (version 3) conversation over an SSH channel. "/" is the server volume. Every path goes through
/// <see cref="ServerFiles.Resolve"/> (no "..", no link leaving the volume) and the denylist of the server, writes
/// respect the disk limit and new files belong to the container user, like in the file manager. Each action needs
/// the matching file permission. Requests are handled one after another in the order they arrive.
/// </summary>
internal sealed class SftpSession : IDisposable
{
    private const int MaxPacketLength = 1024 * 1024 + 1024;
    private const int MaxReadLength = 255 * 1024;
    private const int MaxHandles = 256;
    private const int DirectoryBatch = 100;

    private static readonly EnumerationOptions ListOptions = new() { IgnoreInaccessible = true, AttributesToSkip = 0 };

    private readonly Stream _stream;
    private readonly ServerInstance _server;
    private readonly ServerFiles _files;
    private readonly SftpUser _user;
    private readonly ILogger _logger;
    private readonly string _volume;

    private readonly Dictionary<string, object> _handles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _created = new(StringComparer.Ordinal);
    private long _nextHandle;
    private bool _initialized;

    public SftpSession(Stream stream, ServerInstance server, ServerFiles files, SftpUser user, ILogger logger)
    {
        _stream = stream;
        _server = server;
        _files = files;
        _user = user;
        _logger = logger;
        _volume = files.GetVolume(server);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var header = new byte[4];

        while (!cancellationToken.IsCancellationRequested)
        {
            if (!await ReadExactlyAsync(header, cancellationToken))
                return;

            var length = BinaryPrimitives.ReadUInt32BigEndian(header);

            if (length is < 1 or > MaxPacketLength)
            {
                _logger.LogDebug("SFTP packet of {Length} bytes from user {UserId}, closing", length, _user.UserId);
                return;
            }

            var packet = new byte[length];

            if (!await ReadExactlyAsync(packet, cancellationToken))
                return;

            var response = Handle(packet);

            if (response == null)
                return;

            await _stream.WriteAsync(response, cancellationToken);
            await _stream.FlushAsync(cancellationToken);
        }
    }

    private async Task<bool> ReadExactlyAsync(byte[] buffer, CancellationToken cancellationToken)
        => await _stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken) == buffer.Length;

    // ─── Dispatch ────────────────────────────────────────────────────────────

    /// <summary>The response packet, null closes the connection</summary>
    private byte[]? Handle(byte[] packet)
    {
        var reader = new SftpReader(packet);
        uint id = 0;

        try
        {
            var type = reader.ReadByte();

            if (type == SftpProtocol.Init)
            {
                _initialized = true;
                return new SftpWriter(SftpProtocol.VersionReply)
                    .UInt32(SftpProtocol.Version)
                    .String(SftpProtocol.PosixRename).String("1")
                    .ToArray();
            }

            if (!_initialized)
                return null;

            id = reader.ReadUInt32();

            if (type != SftpProtocol.Close)
                EnsureUsable();

            return type switch
            {
                SftpProtocol.Open => Open(id, ref reader),
                SftpProtocol.Close => Close(id, ref reader),
                SftpProtocol.Read => Read(id, ref reader),
                SftpProtocol.Write => Write(id, ref reader),
                SftpProtocol.Lstat or SftpProtocol.Stat => Stat(id, ref reader),
                SftpProtocol.Fstat => Fstat(id, ref reader),
                SftpProtocol.Setstat => Setstat(id, ref reader),
                SftpProtocol.Fsetstat => Fsetstat(id, ref reader),
                SftpProtocol.Opendir => Opendir(id, ref reader),
                SftpProtocol.Readdir => Readdir(id, ref reader),
                SftpProtocol.Remove => Remove(id, ref reader),
                SftpProtocol.Mkdir => Mkdir(id, ref reader),
                SftpProtocol.Rmdir => Rmdir(id, ref reader),
                SftpProtocol.Realpath => Realpath(id, ref reader),
                SftpProtocol.Rename => Rename(id, ref reader, overwrite: false),
                SftpProtocol.Readlink => Readlink(id, ref reader),
                SftpProtocol.Symlink => Status(id, SftpProtocol.PermissionDenied, "Links can't be created over SFTP"),
                SftpProtocol.Extended => Extended(id, ref reader),
                _ => Status(id, SftpProtocol.OpUnsupported, "Unsupported request")
            };
        }
        catch (SftpBadMessageException e)
        {
            return Status(id, SftpProtocol.BadMessage, e.Message);
        }
        catch (ServerApiException e)
        {
            var code = e.StatusCode switch
            {
                StatusCodes.Status403Forbidden => SftpProtocol.PermissionDenied,
                StatusCodes.Status404NotFound => SftpProtocol.NoSuchFile,
                _ => SftpProtocol.Failure
            };

            return Status(id, code, e.Detail ?? e.Title);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return Status(id, SftpProtocol.NoSuchFile, "No such file");
        }
        catch (UnauthorizedAccessException)
        {
            return Status(id, SftpProtocol.PermissionDenied, "Permission denied");
        }
        catch (IOException e)
        {
            return Status(id, SftpProtocol.Failure, e.Message);
        }
    }

    // ─── Files ───────────────────────────────────────────────────────────────

    private byte[] Open(uint id, ref SftpReader reader)
    {
        var path = reader.ReadString();
        var flags = reader.ReadUInt32();
        var attributes = reader.ReadAttributes();

        var full = Full(path, allowRoot: false);
        CheckDenylist(full);

        if (Directory.Exists(full))
            return Status(id, SftpProtocol.Failure, "Is a directory");

        var exists = ServerFiles.EntryExists(full);
        var create = (flags & SftpProtocol.OpenCreate) != 0;
        var truncate = (flags & SftpProtocol.OpenTruncate) != 0;
        var append = (flags & SftpProtocol.OpenAppend) != 0;
        var write = (flags & SftpProtocol.OpenWrite) != 0 || append;
        var read = (flags & SftpProtocol.OpenRead) != 0 || !write;

        if (read)
            Require(ServerPermissions.FileReadContent);

        if (write)
        {
            if (exists)
                Require(ServerPermissions.FileUpdate);
            else if (create)
                Require(ServerPermissions.FileCreate);
            else
                return Status(id, SftpProtocol.NoSuchFile, "No such file");

            if (exists && create && (flags & SftpProtocol.OpenExclusive) != 0)
                return Status(id, SftpProtocol.Failure, "The file already exists");
        }
        else if (!exists)
        {
            return Status(id, SftpProtocol.NoSuchFile, "No such file");
        }

        if (_handles.Count >= MaxHandles)
            return Status(id, SftpProtocol.Failure, "Too many open files");

        var mode = !write ? FileMode.Open
            : create && truncate ? FileMode.Create
            : create ? FileMode.OpenOrCreate
            : truncate ? FileMode.Truncate
            : FileMode.Open;

        var access = read && write ? FileAccess.ReadWrite : write ? FileAccess.Write : FileAccess.Read;
        var sizeBefore = exists && File.Exists(full) ? new FileInfo(full).Length : 0;

        var stream = new FileStream(full, mode, access, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);

        if (write && truncate && sizeBefore > 0)
            _server.AddDiskBytes(-sizeBefore);

        if (!exists)
        {
            _created.Add(full);
            _files.SetOwner(full);
            ApplyMode(full, attributes);
        }

        return HandleReply(id, new FileHandle(full, stream, write, append));
    }

    private byte[] Close(uint id, ref SftpReader reader)
    {
        var handle = reader.ReadString();

        if (!_handles.Remove(handle, out var entry))
            return Status(id, SftpProtocol.Failure, "Invalid handle");

        (entry as IDisposable)?.Dispose();
        return Status(id, SftpProtocol.Ok);
    }

    private byte[] Read(uint id, ref SftpReader reader)
    {
        var file = GetHandle<FileHandle>(reader.ReadString());
        var offset = ToOffset(reader.ReadUInt64());
        var length = (int)Math.Min(reader.ReadUInt32(), MaxReadLength);

        if (!file.Stream.CanRead)
            return Status(id, SftpProtocol.PermissionDenied, "The file was not opened for reading");

        var buffer = new byte[length];
        file.Stream.Position = offset;

        var total = 0;

        while (total < length)
        {
            var count = file.Stream.Read(buffer, total, length - total);

            if (count == 0)
                break;

            total += count;
        }

        if (total == 0)
            return Status(id, SftpProtocol.Eof, "End of file");

        return new SftpWriter(SftpProtocol.Data).UInt32(id).Bytes(buffer.AsSpan(0, total)).ToArray();
    }

    private byte[] Write(uint id, ref SftpReader reader)
    {
        var file = GetHandle<FileHandle>(reader.ReadString());
        var offset = ToOffset(reader.ReadUInt64());
        var data = reader.ReadBytes();

        if (!file.Writable)
            return Status(id, SftpProtocol.PermissionDenied, "The file was not opened for writing");

        var stream = file.Stream;

        if (file.Append)
            offset = stream.Length;

        var growth = Math.Max(0, offset + data.Length - stream.Length);

        if (growth > _server.GetRemainingDiskBytes())
            return Status(id, SftpProtocol.Failure, "Disk limit exceeded: the server does not have enough disk space left");

        stream.Position = offset;
        stream.Write(data);
        _server.AddDiskBytes(growth);

        return Status(id, SftpProtocol.Ok);
    }

    private byte[] Remove(uint id, ref SftpReader reader)
    {
        var path = reader.ReadString();
        Require(ServerPermissions.FileDelete);

        var full = Full(path, allowRoot: false);

        if (!ServerFiles.EntryExists(full))
            return Status(id, SftpProtocol.NoSuchFile, "No such file");

        var info = new FileInfo(full);

        if (info.LinkTarget == null && Directory.Exists(full))
            return Status(id, SftpProtocol.Failure, "Is a directory");

        CheckDenylist(full);

        var size = info.LinkTarget == null && info.Exists ? info.Length : 0;
        ServerFiles.DeleteEntry(full);
        _server.AddDiskBytes(-size);
        _created.Remove(full);

        return Status(id, SftpProtocol.Ok);
    }

    private byte[] Rename(uint id, ref SftpReader reader, bool overwrite)
    {
        var oldPath = reader.ReadString();
        var newPath = reader.ReadString();
        Require(ServerPermissions.FileUpdate);

        var from = Full(oldPath, allowRoot: false);
        var to = Full(newPath, allowRoot: false);

        if (!ServerFiles.EntryExists(from))
            return Status(id, SftpProtocol.NoSuchFile, "No such file");

        var denylist = ServerFiles.GetDenylist(_server);
        ServerFiles.CheckDenylist(denylist, _volume, from, recursive: true);
        ServerFiles.CheckDenylist(denylist, _volume, to);

        if (string.Equals(from, to, StringComparison.Ordinal))
            return Status(id, SftpProtocol.Ok);

        if (!Directory.Exists(Path.GetDirectoryName(to)))
            return Status(id, SftpProtocol.NoSuchFile, "The target directory does not exist");

        var fromIsDirectory = new FileInfo(from).LinkTarget == null && Directory.Exists(from);

        if (fromIsDirectory && ServerFileSystem.IsInside(from, to))
            return Status(id, SftpProtocol.Failure, "A directory can't be moved into itself");

        if (ServerFiles.EntryExists(to))
        {
            var target = new FileInfo(to);

            if (!overwrite || fromIsDirectory || (target.LinkTarget == null && Directory.Exists(to)))
                return Status(id, SftpProtocol.Failure, "The target already exists");

            var size = target.LinkTarget == null && target.Exists ? target.Length : 0;
            ServerFiles.DeleteEntry(to);
            _server.AddDiskBytes(-size);
        }

        // links are moved themselves, never their targets
        if (fromIsDirectory)
            Directory.Move(from, to);
        else
            File.Move(from, to);

        if (_created.Remove(from))
            _created.Add(to);

        return Status(id, SftpProtocol.Ok);
    }

    // ─── Directories ─────────────────────────────────────────────────────────

    private byte[] Opendir(uint id, ref SftpReader reader)
    {
        var path = reader.ReadString();
        Require(ServerPermissions.FileRead);

        var full = Full(path, allowRoot: true);

        if (File.Exists(full))
            return Status(id, SftpProtocol.Failure, "Not a directory");

        if (!Directory.Exists(full))
            return Status(id, SftpProtocol.NoSuchFile, "No such directory");

        if (_handles.Count >= MaxHandles)
            return Status(id, SftpProtocol.Failure, "Too many open directories");

        var entries = new DirectoryInfo(full).EnumerateFileSystemInfos("*", ListOptions).GetEnumerator();
        return HandleReply(id, new DirectoryHandle(entries));
    }

    private byte[] Readdir(uint id, ref SftpReader reader)
    {
        var directory = GetHandle<DirectoryHandle>(reader.ReadString());
        var batch = new List<FileEntryResponse>();

        while (batch.Count < DirectoryBatch && directory.Entries.MoveNext())
        {
            try
            {
                batch.Add(ServerFiles.ToEntry(_volume, directory.Entries.Current));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // deleted or unreadable while listing
            }
        }

        if (batch.Count == 0)
            return Status(id, SftpProtocol.Eof, "End of directory");

        var writer = new SftpWriter(SftpProtocol.Name).UInt32(id).UInt32((uint)batch.Count);

        foreach (var entry in batch)
            writer.String(entry.Name).String(LongName(entry)).Attributes(ToAttributes(entry));

        return writer.ToArray();
    }

    private byte[] Mkdir(uint id, ref SftpReader reader)
    {
        var path = reader.ReadString();
        var attributes = reader.ReadAttributes();
        Require(ServerPermissions.FileCreate);

        var full = Full(path, allowRoot: false);
        CheckDenylist(full);

        if (ServerFiles.EntryExists(full))
            return Status(id, SftpProtocol.Failure, "Already exists");

        if (!Directory.Exists(Path.GetDirectoryName(full)))
            return Status(id, SftpProtocol.NoSuchFile, "The parent directory does not exist");

        Directory.CreateDirectory(full);
        _files.SetOwner(full);
        _created.Add(full);
        ApplyMode(full, attributes);

        return Status(id, SftpProtocol.Ok);
    }

    private byte[] Rmdir(uint id, ref SftpReader reader)
    {
        var path = reader.ReadString();
        Require(ServerPermissions.FileDelete);

        var full = Full(path, allowRoot: false);

        if (new FileInfo(full).LinkTarget != null || !Directory.Exists(full))
            return Status(id, File.Exists(full) ? SftpProtocol.Failure : SftpProtocol.NoSuchFile, "No such directory");

        CheckDenylist(full);

        if (Directory.EnumerateFileSystemEntries(full).Any())
            return Status(id, SftpProtocol.Failure, "The directory is not empty");

        Directory.Delete(full, recursive: false);
        _created.Remove(full);

        return Status(id, SftpProtocol.Ok);
    }

    // ─── Attributes and paths ────────────────────────────────────────────────

    private byte[] Stat(uint id, ref SftpReader reader)
    {
        var path = reader.ReadString();
        Require(ServerPermissions.FileRead);

        var full = Full(path, allowRoot: true);

        if (!ServerFiles.EntryExists(full))
            return Status(id, SftpProtocol.NoSuchFile, "No such file");

        return AttrsReply(id, Describe(full));
    }

    private byte[] Fstat(uint id, ref SftpReader reader)
    {
        var file = GetHandle<FileHandle>(reader.ReadString());
        return AttrsReply(id, Describe(file.Path));
    }

    private byte[] Setstat(uint id, ref SftpReader reader)
    {
        var path = reader.ReadString();
        var attributes = reader.ReadAttributes();

        var full = Full(path, allowRoot: false);

        if (!ServerFiles.EntryExists(full))
            return Status(id, SftpProtocol.NoSuchFile, "No such file");

        return ApplyAttributes(id, full, attributes, null);
    }

    private byte[] Fsetstat(uint id, ref SftpReader reader)
    {
        var file = GetHandle<FileHandle>(reader.ReadString());
        var attributes = reader.ReadAttributes();

        return ApplyAttributes(id, file.Path, attributes, file);
    }

    /// <summary>
    /// Size, mode and times; owners are ignored. Needs file.update, except for mode and times of files created in this
    /// session (clients set them right after an upload, which file.create alone must allow).
    /// </summary>
    private byte[] ApplyAttributes(uint id, string full, SftpAttributes attributes, FileHandle? handle)
    {
        var resize = (attributes.Flags & SftpProtocol.AttrSize) != 0;

        if (resize || !_created.Contains(full))
            Require(ServerPermissions.FileUpdate);

        CheckDenylist(full);

        if (resize)
        {
            if (Directory.Exists(full))
                return Status(id, SftpProtocol.Failure, "Is a directory");

            var size = ToOffset(attributes.Size);
            var current = handle?.Stream.Length ?? new FileInfo(full).Length;
            var growth = size - current;

            if (growth > 0 && growth > _server.GetRemainingDiskBytes())
                return Status(id, SftpProtocol.Failure, "Disk limit exceeded: the server does not have enough disk space left");

            if (handle is { Writable: true })
            {
                handle.Stream.SetLength(size);
            }
            else
            {
                using var stream = new FileStream(full, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                stream.SetLength(size);
            }

            _server.AddDiskBytes(growth);
        }

        ApplyMode(full, attributes);

        if ((attributes.Flags & SftpProtocol.AttrAcModTime) != 0)
        {
            var accessed = DateTimeOffset.FromUnixTimeSeconds(attributes.AccessTime).UtcDateTime;
            var modified = DateTimeOffset.FromUnixTimeSeconds(attributes.ModifyTime).UtcDateTime;

            if (Directory.Exists(full))
            {
                Directory.SetLastAccessTimeUtc(full, accessed);
                Directory.SetLastWriteTimeUtc(full, modified);
            }
            else
            {
                File.SetLastAccessTimeUtc(full, accessed);
                File.SetLastWriteTimeUtc(full, modified);
            }
        }

        return Status(id, SftpProtocol.Ok);
    }

    /// <summary>Sets the permission bits when the client sent them; setuid / setgid are never set (like chmod in the file manager)</summary>
    private static void ApplyMode(string full, SftpAttributes attributes)
    {
        if ((attributes.Flags & SftpProtocol.AttrPermissions) == 0 || OperatingSystem.IsWindows())
            return;

        var mode = (UnixFileMode)(attributes.Permissions & 0xFFF) & ~(UnixFileMode.SetUser | UnixFileMode.SetGroup);
        File.SetUnixFileMode(full, mode);
    }

    private byte[] Realpath(uint id, ref SftpReader reader)
    {
        var path = Normalize(reader.ReadString());

        return new SftpWriter(SftpProtocol.Name).UInt32(id).UInt32(1)
            .String(path).String(path).Attributes(new SftpAttributes())
            .ToArray();
    }

    private byte[] Readlink(uint id, ref SftpReader reader)
    {
        var path = reader.ReadString();
        Require(ServerPermissions.FileRead);

        var full = Full(path, allowRoot: false);

        if (new FileInfo(full).LinkTarget == null)
            return Status(id, SftpProtocol.Failure, "Not a link");

        // the target as path of the server, a link leaving the volume was already refused by Full()
        var target = "/" + ServerFileSystem.ToRelative(ServerFileSystem.GetRealPath(_volume), ServerFileSystem.GetRealPath(full));

        return new SftpWriter(SftpProtocol.Name).UInt32(id).UInt32(1)
            .String(target).String(target).Attributes(new SftpAttributes())
            .ToArray();
    }

    private byte[] Extended(uint id, ref SftpReader reader)
    {
        var name = reader.ReadString();

        return name == SftpProtocol.PosixRename
            ? Rename(id, ref reader, overwrite: true)
            : Status(id, SftpProtocol.OpUnsupported, $"Unsupported extension {name}");
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>"/a/./b/../c" → "/a/c", relative paths start at "/" (the volume), ".." never goes above it</summary>
    internal static string Normalize(string path)
    {
        var parts = new List<string>();

        foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
                continue;

            if (part == "..")
            {
                if (parts.Count > 0)
                    parts.RemoveAt(parts.Count - 1);

                continue;
            }

            parts.Add(part);
        }

        return "/" + string.Join('/', parts);
    }

    private string Full(string path, bool allowRoot) => ServerFiles.Resolve(_volume, Normalize(path), allowRoot);

    private void CheckDenylist(string full) => ServerFiles.CheckDenylist(ServerFiles.GetDenylist(_server), _volume, full);

    private void Require(string permission)
    {
        if (!_user.Has(permission))
            throw ServerApiException.Forbidden("Missing permission", $"You need the permission '{permission}' on this server");
    }

    /// <summary>Suspended, installing, restoring or deleted servers can't be changed or read</summary>
    private void EnsureUsable()
    {
        if (_server.Deleted)
            throw ServerApiException.Conflict("The server was deleted");

        if (_server.Configuration.Suspended)
            throw ServerApiException.Conflict("The server is suspended");

        if (_server.Installing)
            throw ServerApiException.Conflict("The server is being installed");

        if (_server.Restoring)
            throw ServerApiException.Conflict("A backup is being restored");
    }

    private FileEntryResponse Describe(string full)
    {
        FileSystemInfo info = Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full);
        return ServerFiles.ToEntry(_volume, info);
    }

    private static SftpAttributes ToAttributes(FileEntryResponse entry)
    {
        var mode = Convert.ToUInt32(entry.ModeBits, 8) & 0xFFF;
        var time = (uint)Math.Clamp(entry.ModifiedAt.ToUnixTimeSeconds(), 0, uint.MaxValue);

        return new SftpAttributes
        {
            Flags = SftpProtocol.AttrSize | SftpProtocol.AttrPermissions | SftpProtocol.AttrAcModTime,
            Size = (ulong)Math.Max(0, entry.Size),
            Permissions = (entry.IsDirectory ? SftpProtocol.TypeDirectory : SftpProtocol.TypeFile) | mode,
            AccessTime = time,
            ModifyTime = time
        };
    }

    /// <summary>"ls -l" line shown by command line clients</summary>
    private static string LongName(FileEntryResponse entry)
    {
        var modified = entry.ModifiedAt.UtcDateTime;
        var date = modified < DateTime.UtcNow.AddMonths(-6)
            ? modified.ToString("MMM dd  yyyy", CultureInfo.InvariantCulture)
            : modified.ToString("MMM dd HH:mm", CultureInfo.InvariantCulture);

        var mode = entry.IsDirectory && entry.Mode.StartsWith('l') ? "d" + entry.Mode[1..] : entry.Mode;

        return string.Create(CultureInfo.InvariantCulture, $"{mode} 1 midnight midnight {entry.Size,12} {date} {entry.Name}");
    }

    private static long ToOffset(ulong value)
        => value > long.MaxValue ? throw new SftpBadMessageException("Offset too large") : (long)value;

    private byte[] HandleReply(uint id, object handle)
    {
        var name = (++_nextHandle).ToString(CultureInfo.InvariantCulture);
        _handles[name] = handle;

        return new SftpWriter(SftpProtocol.Handle).UInt32(id).Bytes(Encoding.ASCII.GetBytes(name)).ToArray();
    }

    private T GetHandle<T>(string name) where T : class
        => _handles.GetValueOrDefault(name) as T ?? throw ServerApiException.BadRequest("Invalid handle");

    private static byte[] AttrsReply(uint id, FileEntryResponse entry)
        => new SftpWriter(SftpProtocol.Attrs).UInt32(id).Attributes(ToAttributes(entry)).ToArray();

    private static byte[] Status(uint id, uint code, string message = "")
        => new SftpWriter(SftpProtocol.Status).UInt32(id).UInt32(code).String(message).String("en").ToArray();

    public void Dispose()
    {
        foreach (var handle in _handles.Values)
            (handle as IDisposable)?.Dispose();

        _handles.Clear();

        // sizes changed by many small writes, truncates and deletes: measure once for exact numbers
        _files.MeasureInBackground(_server);
    }

    private sealed class FileHandle(string path, FileStream stream, bool writable, bool append) : IDisposable
    {
        public string Path { get; } = path;
        public FileStream Stream { get; } = stream;
        public bool Writable { get; } = writable;
        public bool Append { get; } = append;

        public void Dispose() => Stream.Dispose();
    }

    private sealed class DirectoryHandle(IEnumerator<FileSystemInfo> entries) : IDisposable
    {
        public IEnumerator<FileSystemInfo> Entries { get; } = entries;

        public void Dispose() => Entries.Dispose();
    }
}
