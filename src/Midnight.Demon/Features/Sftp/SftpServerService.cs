using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Events;
using Microsoft.DevTunnels.Ssh.Messages;
using Midnight.Demon.Core.Configuration;
using Midnight.Demon.Core.Panel;
using Midnight.Demon.Features.Servers;
using Midnight.Demon.Features.Servers.Files;
using Midnight.Shared.Http.Demon;

namespace Midnight.Demon.Features.Sftp;

/// <summary>
/// SFTP server on <see cref="DemonConfiguration.SftpPort"/>. Logins are "{panel username}.{first 8 characters of the
/// server uuid}" with the panel password, checked by the panel (POST /api/nodes/remote/sftp/auth). Only password logins
/// and the "sftp" subsystem are offered: no shell, no exec, no port forwarding. The host keys are created on the first
/// start and kept in <see cref="DemonConfiguration.SftpHostKeyDirectory"/>.
/// </summary>
public sealed class SftpServerService : BackgroundService
{
    private const int MaxConnections = 512;
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromSeconds(60);

    private readonly DemonConfiguration _configuration;
    private readonly PanelClient _panel;
    private readonly ServerManager _servers;
    private readonly ServerFiles _files;
    private readonly ILogger<SftpServerService> _logger;
    private readonly ILogger _sessionLogger;
    private readonly SemaphoreSlim _connections = new(MaxConnections, MaxConnections);
    private readonly TraceSource _trace = new("Midnight.Sftp", SourceLevels.Warning);

    public SftpServerService(DemonConfiguration configuration, PanelClient panel, ServerManager servers, ServerFiles files,
        ILogger<SftpServerService> logger, ILoggerFactory loggerFactory)
    {
        _configuration = configuration;
        _panel = panel;
        _servers = servers;
        _files = files;
        _logger = logger;
        _sessionLogger = loggerFactory.CreateLogger(typeof(SftpSession).FullName!);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_configuration.SftpEnabled)
        {
            _logger.LogInformation("SFTP is disabled (SftpEnabled = false)");
            return;
        }

        IKeyPair[] hostKeys;

        try
        {
            hostKeys = LoadHostKeys();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(e, "SFTP is not available: the host keys in {Directory} could not be loaded or created", GetHostKeyDirectory());
            return;
        }

        var listener = CreateListener();

        try
        {
            listener.Start();
        }
        catch (SocketException e)
        {
            _logger.LogError("SFTP is not available: port {Port} could not be opened ({Error})", _configuration.SftpPort, e.Message);
            return;
        }

        _logger.LogInformation("SFTP listening on port {Port}", _configuration.SftpPort);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stoppingToken);

                if (!_connections.Wait(0))
                {
                    _logger.LogWarning("Refused an SFTP connection: {Max} connections are open", MaxConnections);
                    client.Dispose();
                    continue;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await HandleConnectionAsync(client, hostKeys, stoppingToken);
                    }
                    finally
                    {
                        client.Dispose();
                        _connections.Release();
                    }
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutdown
        }
        finally
        {
            listener.Stop();
        }
    }

    private TcpListener CreateListener()
    {
        // dual stack when the host has IPv6, IPv4 only otherwise
        if (Socket.OSSupportsIPv6)
        {
            try
            {
                var listener = new TcpListener(IPAddress.IPv6Any, _configuration.SftpPort);
                listener.Server.DualMode = true;
                return listener;
            }
            catch (SocketException)
            {
                // IPv6 disabled
            }
        }

        return new TcpListener(IPAddress.Any, _configuration.SftpPort);
    }

    private async Task HandleConnectionAsync(TcpClient client, IKeyPair[] hostKeys, CancellationToken stoppingToken)
    {
        var address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
        var ip = address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4().ToString() : address?.ToString();

        SftpUser? user = null;

        var configuration = new SshSessionConfiguration();
        configuration.AuthenticationMethods.Remove(AuthenticationMethods.PublicKey);
        configuration.AuthenticationMethods.Remove(AuthenticationMethods.KeyboardInteractive);
        configuration.AuthenticationMethods.Remove(AuthenticationMethods.HostBased);
        configuration.KeepAliveTimeoutInSeconds = 60;

        using var session = new SshServerSession(configuration, _trace);
        session.Credentials = new SshServerCredentials(hostKeys);

        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Closed += (_, _) => closed.TrySetResult();
        session.Disconnected += (_, _) => closed.TrySetResult();

        session.Authenticating += (_, e) => e.AuthenticationTask = AuthenticateAsync(e, ip, authenticated => user = authenticated);

        session.ChannelOpening += (_, e) =>
        {
            // only "session" channels: no port forwarding
            if (e.Channel.ChannelType != SshChannel.SessionChannelType)
            {
                e.FailureReason = SshChannelOpenFailureReason.UnknownChannelType;
                return;
            }

            var started = false;
            var channel = e.Channel;

            channel.Request += (_, request) =>
            {
                // shell, exec, pty, env, ... are refused (IsAuthorized stays false)
                if (request.RequestType != SubsystemRequestMessage.RequestName || started || user is not { } current)
                    return;

                if (request.Request.ConvertTo<SubsystemRequestMessage>().Subsystem != "sftp")
                    return;

                started = true;
                request.IsAuthorized = true;
                _ = Task.Run(() => RunSftpAsync(channel, current, ip, stoppingToken), CancellationToken.None);
            };
        };

        try
        {
            await using var stream = client.GetStream();
            await session.ConnectAsync(stream, stoppingToken);

            // a client that never logs in must not keep the connection open
            await Task.WhenAny(closed.Task, Task.Delay(LoginTimeout, stoppingToken));

            if (user == null || closed.Task.IsCompleted)
                return;

            await closed.Task.WaitAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutdown
        }
        catch (Exception e)
        {
            _logger.LogDebug("SFTP connection from {Ip} ended: {Error}", ip, e.Message);
        }
    }

    private async Task<ClaimsPrincipal?> AuthenticateAsync(SshAuthenticatingEventArgs e, string? ip, Action<SftpUser> authenticated)
    {
        if (e.AuthenticationType != SshAuthenticationType.ClientPassword ||
            string.IsNullOrEmpty(e.Username) || string.IsNullOrEmpty(e.Password) ||
            e.Username.Length > 128 || e.Password.Length > 1024)
        {
            return null;
        }

        try
        {
            var (result, refusal) = await _panel.AuthenticateSftpAsync(
                new DemonSftpAuthRequest { Username = e.Username, Password = e.Password, IpAddress = ip }, e.Cancellation);

            if (result == null)
            {
                _logger.LogInformation("Refused SFTP login '{Username}' from {Ip} ({Status})", e.Username, ip, (int?)refusal);
                return null;
            }

            if (_servers.Get(result.ServerUuid) == null)
            {
                _logger.LogWarning("SFTP login for server {Uuid}, which is not loaded on this node", result.ServerUuid);
                return null;
            }

            authenticated(new SftpUser(result.ServerUuid, result.UserId, result.Permissions));
            _logger.LogInformation("SFTP login of user {UserId} on server {Uuid} from {Ip}", result.UserId, result.ServerUuid, ip);

            return new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, result.UserId.ToString())], "sftp"));
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning("SFTP login '{Username}' from {Ip} failed, the panel is not reachable: {Error}", e.Username, ip, exception.Message);
            return null;
        }
    }

    private async Task RunSftpAsync(SshChannel channel, SftpUser user, string? ip, CancellationToken stoppingToken)
    {
        // disposing the stream closes the channel
        using var stream = new SshStream(channel);

        var server = _servers.Get(user.ServerUuid);

        if (server == null)
            return;

        using var sftp = new SftpSession(stream, server, _files, user, _sessionLogger);

        try
        {
            await sftp.RunAsync(stoppingToken);
        }
        catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            _logger.LogDebug("SFTP session of user {UserId} from {Ip} ended: {Error}", user.UserId, ip, e.Message);
        }
    }

    // ─── Host keys ───────────────────────────────────────────────────────────

    private string GetHostKeyDirectory() => string.IsNullOrWhiteSpace(_configuration.SftpHostKeyDirectory)
        ? Path.Combine(_configuration.DataPath, "sftp")
        : _configuration.SftpHostKeyDirectory;

    /// <summary>ECDSA P-256 and RSA, created once and reused so clients don't warn about a changed host key</summary>
    private IKeyPair[] LoadHostKeys()
    {
        var directory = GetHostKeyDirectory();

        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return
        [
            LoadOrCreate(Path.Combine(directory, "host_key_ecdsa"), SshAlgorithms.PublicKey.ECDsaSha2Nistp256, null),
            LoadOrCreate(Path.Combine(directory, "host_key_rsa"), SshAlgorithms.PublicKey.RsaWithSha512, 3072)
        ];
    }

    private IKeyPair LoadOrCreate(string path, PublicKeyAlgorithm algorithm, int? bits)
    {
        if (File.Exists(path))
            return KeyPair.ImportKeyFile(path);

        var key = algorithm.GenerateKeyPair(bits);
        var temporary = path + ".tmp";

        KeyPair.ExportPrivateKeyFile(key, temporary);

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        File.Move(temporary, path, overwrite: true);
        _logger.LogInformation("Created the SFTP host key {Path}", path);

        return key;
    }

    public override void Dispose()
    {
        _connections.Dispose();
        base.Dispose();
    }
}
