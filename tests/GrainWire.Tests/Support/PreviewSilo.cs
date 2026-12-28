using System.Diagnostics;
using System.Globalization;

namespace GrainWire.Tests.Support;

/// <summary>
/// A silo with a gateway of the published 0.1.0-preview.1 in a test cluster, as a process of its own
/// (tests/GrainWire.PreviewSilo). It ends with the tests' process, whatever becomes of that.
/// </summary>
public sealed class PreviewSilo : IAsyncDisposable
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(60);
    private readonly Process _process;
    private readonly int _httpPort;

    private PreviewSilo(Process process, int httpPort, int gatewayPort, SiloAddress siloAddress)
    {
        _process = process;
        _httpPort = httpPort;
        GatewayPort = gatewayPort;
        SiloAddress = siloAddress;
    }

    public SiloAddress SiloAddress { get; }

    /// <summary>The port for Orleans clients.</summary>
    public int GatewayPort { get; }

    public string MqttUrl => $"ws://127.0.0.1:{_httpPort}/mqtt";

    /// <summary>Starts one and waits until it has joined the cluster.</summary>
    /// <param name="cluster">The cluster. Its first silo runs already.</param>
    /// <param name="storage">The folder in which the silos of the cluster store their rooms.</param>
    public static async Task<PreviewSilo> Start(TestClusterInfo cluster, string storage)
    {
        int httpPort = Ports.Next();
        int gatewayPort = Ports.Next();
        ProcessStartInfo start = new("dotnet")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in (string[])[Program(), "--cluster", cluster.ClusterId, "--storage", storage,
            "--primary-port", Text(cluster.PrimarySiloPort), "--silo-port", Text(Ports.Next()), "--gateway-port", Text(gatewayPort),
            "--http-port", Text(httpPort)])
        {
            start.ArgumentList.Add(argument);
        }

        Process process = Process.Start(start)!;   // never null for an executable started without the shell
        try
        {
            Task<string> errors = process.StandardError.ReadToEndAsync();
            string? line = await process.StandardOutput.ReadLineAsync().WaitAsync(s_limit);
            if (line?.Split(' ') is not ["ready", string address])
            {
                throw new InvalidOperationException($"The silo of 0.1.0-preview.1 did not start: {line} {await errors.WaitAsync(s_limit)}");
            }

            cluster.GatewayPorts.Add(gatewayPort);
            return new PreviewSilo(process, httpPort, gatewayPort, SiloAddress.FromParsableString(address));
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            process.Dispose();
            throw;
        }
    }

    /// <summary>Sends a room the command "add" with this version's <c>IRoomCommands</c>.</summary>
    /// <returns>The status of the result.</returns>
    public Task<string> Add(RoomAddress room, int by) => Post($"add/{room.Id}/{by}");

    /// <summary>Calls the room's own grain method that throws, from this version.</summary>
    /// <returns>The type and the message of the exception that the caller got.</returns>
    public Task<string> Fail(RoomAddress room, string how) => Post($"fail/{room.Id}/{how}");

    /// <summary>Stops the silo as a deployment does.</summary>
    public async Task StopAsync()
    {
        _process.StandardInput.Close();
        await _process.WaitForExitAsync().WaitAsync(s_limit);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync().WaitAsync(s_limit);
        }

        _process.Dispose();
    }

    private async Task<string> Post(string path)
    {
        using HttpClient http = new();
        using HttpResponseMessage response = await http.PostAsync(new Uri($"http://127.0.0.1:{_httpPort}/{path}"), content: null);
        return await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync();
    }

    private static string Text(int port) => port.ToString(CultureInfo.InvariantCulture);

    /// <summary>The program, built beside the tests: the same configuration and framework.</summary>
    private static string Program()
    {
        DirectoryInfo framework = new(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        string tests = framework.Parent!.Parent!.Parent!.Parent!.FullName;   // tests/GrainWire.Tests/bin/Release/net11.0
        return Path.Combine(tests, "GrainWire.PreviewSilo", "bin", framework.Parent.Name, framework.Name, "GrainWire.PreviewSilo.dll");
    }
}
