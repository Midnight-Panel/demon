using System.Text;
using Microsoft.DevTunnels.Ssh.IO;
using Microsoft.DevTunnels.Ssh.Messages;

namespace Midnight.Demon.Features.Sftp;

/// <summary>"subsystem" channel request (RFC 4254 6.5), the library has no typed message for it</summary>
public class SubsystemRequestMessage : ChannelRequestMessage
{
    public const string RequestName = "subsystem";

    public string? Subsystem { get; set; }

    protected override void OnRead(ref SshDataReader reader)
    {
        base.OnRead(ref reader);
        Subsystem = reader.ReadString(Encoding.UTF8);
    }
}
