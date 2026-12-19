using System.IO.Pipes;
using System.Text.Json.Nodes;
using JeekTools.Mcp;
using Xunit;

namespace JeekTools.Tests;

public sealed class McpTests
{
    [Fact]
    public void McpProtocol_NegotiatesKnownVersionAndFallsBack()
    {
        Assert.Equal("2024-11-05", McpProtocol.NegotiateProtocolVersion("2024-11-05"));
        Assert.Equal(McpProtocol.SupportedProtocolVersion, McpProtocol.NegotiateProtocolVersion("1999-01-01"));
        Assert.Equal(McpProtocol.SupportedProtocolVersion, McpProtocol.NegotiateProtocolVersion(null));
    }

    [Fact]
    public async Task McpHost_StopOnDifferentThread_DoesNotThrow()
    {
        var pipeName = "JeekTools.Test." + Guid.NewGuid().ToString("N");
        var host = new McpHost(new McpHostOptions
        {
            ServerName = "test",
            ServerTitle = "Test",
            PipeName = pipeName,
            DefaultPort = 0,
        });
        host.Start();
        await Task.Run(host.Stop);
        Assert.Equal("", host.PipeName);
    }

    [Fact]
    public async Task McpPipeServer_HandlesInvalidMethodTypeAndCancellationCleanly()
    {
        var pipeName = "JeekTools.PipeTest." + Guid.NewGuid().ToString("N");
        var host = new McpHost(new McpHostOptions
        {
            ServerName = "test",
            ServerTitle = "Test",
            PipeName = pipeName,
            DefaultPort = 0,
        });
        host.Start();
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(3000);
            using var writer = new StreamWriter(client, McpProtocol.Utf8, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, McpProtocol.Utf8, leaveOpen: true);

            await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":123}""");
            var line = await reader.ReadLineAsync();
            var parsed = JsonNode.Parse(line!)!.AsObject();
            Assert.Equal(-32600, parsed["error"]!["code"]!.GetValue<int>());

            await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}""");
            var initLine = await reader.ReadLineAsync();
            var init = JsonNode.Parse(initLine!)!.AsObject();
            Assert.Equal("2025-03-26", init["result"]!["protocolVersion"]!.GetValue<string>());
        }
        finally
        {
            host.Stop();
        }
    }
}
