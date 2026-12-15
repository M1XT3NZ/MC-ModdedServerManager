using System.IO;
using System.Net.Sockets;
using System.Text;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Infrastructure.Rcon;

public sealed class RconService : IRconService
{
    private const int PacketTypeAuth = 3;
    private const int PacketTypeCommand = 2;
    private readonly ILogger<RconService> _logger;

    public RconService(ILogger<RconService> logger)
    {
        _logger = logger;
    }

    public async Task<OperationResult<string>> SendCommandAsync(ServerProfile profile, string command, CancellationToken cancellationToken)
    {
        if (!profile.Rcon.Enabled)
        {
            return OperationResult<string>.Fail("RCON is not enabled for this server.");
        }

        if (string.IsNullOrWhiteSpace(profile.Rcon.Password))
        {
            return OperationResult<string>.Fail("RCON password is missing.");
        }

        // A frozen server can accept the connection and never answer; without a limit, Stop would wait forever
        // and never reach its timeout and force kill.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(profile.Rcon.Host, profile.Rcon.Port, token);
            await using var stream = client.GetStream();

            var requestId = Random.Shared.Next(1, int.MaxValue);
            await WritePacketAsync(stream, requestId, PacketTypeAuth, profile.Rcon.Password, token);
            var authResponse = await ReadPacketAsync(stream, token);
            if (authResponse.RequestId == -1)
            {
                return OperationResult<string>.Fail("RCON authentication failed.");
            }

            requestId++;
            await WritePacketAsync(stream, requestId, PacketTypeCommand, command, token);
            var commandResponse = await ReadPacketAsync(stream, token);
            return OperationResult<string>.Ok(commandResponse.Payload, "RCON command sent.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return OperationResult<string>.Fail("RCON did not answer within 30 seconds.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "RCON command failed for {ServerName}", profile.ServerName);
            return OperationResult<string>.Fail($"RCON command failed: {ex.Message}", ex);
        }
    }

    private static async Task WritePacketAsync(NetworkStream stream, int requestId, int type, string payload, CancellationToken cancellationToken)
    {
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var length = 4 + 4 + payloadBytes.Length + 2;
        var packet = new byte[4 + length];
        WriteInt32(packet, 0, length);
        WriteInt32(packet, 4, requestId);
        WriteInt32(packet, 8, type);
        Buffer.BlockCopy(payloadBytes, 0, packet, 12, payloadBytes.Length);
        packet[^2] = 0;
        packet[^1] = 0;
        await stream.WriteAsync(packet, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static async Task<RconPacket> ReadPacketAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var lengthBytes = await ReadExactlyAsync(stream, 4, cancellationToken);
        var length = BitConverter.ToInt32(lengthBytes, 0);
        // Minecraft sends up to 4096 bytes of text per packet, plus 10 bytes of header.
        if (length < 10 || length > 4096 + 10)
        {
            throw new InvalidDataException($"Invalid RCON packet length: {length}");
        }

        var body = await ReadExactlyAsync(stream, length, cancellationToken);
        var requestId = BitConverter.ToInt32(body, 0);
        var type = BitConverter.ToInt32(body, 4);
        var payloadLength = Math.Max(0, length - 10);
        var payload = Encoding.UTF8.GetString(body, 8, payloadLength);
        return new RconPacket(requestId, type, payload);
    }

    private static async Task<byte[]> ReadExactlyAsync(NetworkStream stream, int length, CancellationToken cancellationToken)
    {
        var buffer = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, length - offset), cancellationToken);
            if (read == 0)
            {
                throw new IOException("RCON connection closed unexpectedly.");
            }

            offset += read;
        }

        return buffer;
    }

    private static void WriteInt32(byte[] buffer, int offset, int value)
    {
        var bytes = BitConverter.GetBytes(value);
        Buffer.BlockCopy(bytes, 0, buffer, offset, 4);
    }

    private readonly record struct RconPacket(int RequestId, int Type, string Payload);
}
