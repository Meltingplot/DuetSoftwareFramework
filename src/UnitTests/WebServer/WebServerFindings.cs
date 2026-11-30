using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NUnit.Framework;

namespace UnitTests.WebServer;

using File = System.IO.File;
using HttpClient = System.Net.Http.HttpClient;

/// <summary>
/// Reproducers of bugs that the DWS tests found. They are explicit so that the suite stays green; each one asserts the documented or
/// reference behaviour and fails until the bug is fixed
/// </summary>
[TestFixture]
public class WebServerFindings : WebServerFixture
{
    protected override void ConfigureDws(JsonObject config) => config["SessionTimeout"] = 3000;

    [SetUp]
    public async Task ResetAsync()
    {
        await SetPasswordAsync(DuetAPI.Connection.Defaults.Password);
        await ClearSessionsAsync();
    }

    /// <summary>
    /// A failed rr_upload keeps the file it was meant to replace. rr_upload writes to name + ".part", deletes only that file on a CRC mismatch
    /// or another error and moves it over the original only on success (RepRapFirmwareEndpoints.cs:258-296), as RRF does
    /// (UploadingNetworkResponder.cpp:59-62 with UPLOAD_EXTENSION ".part" from Configuration.h:314, then :108-128) and as PUT /machine/file of
    /// DWS does (MachineEndpoints.cs:269-291). Before, rr_upload wrote straight into the target and deleted it on a CRC mismatch
    /// </summary>
    [Test]
    public async Task FailedUploadKeepsExistingFile()
    {
        string file = Path.Combine(Dcs.BaseDirectory, "gcodes", "keep.g");
        await File.WriteAllTextAsync(file, "original");
        using HttpClient client = CreateClient(0);
        string key = await ConnectAsync(client);

        byte[] body = Encoding.UTF8.GetBytes("replacement");
        string wrongCrc = (RequestFuzz.Crc32(body) ^ 1).ToString("x8");
        using HttpResponseMessage response = await SendAsync(client, HttpMethod.Post, $"rr_upload?name=0:/gcodes/keep.g&crc32={wrongCrc}", key, new ByteArrayContent(body));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("{\"err\":1}"));

        Assert.That(File.Exists(file), Is.True, "The existing file was deleted");
        Assert.That(await File.ReadAllTextAsync(file), Is.EqualTo("original"));
        Assert.That(File.Exists(file + ".part"), Is.False, "The partial file was left behind");
    }

    /// <summary>
    /// An upload under the name of a file that is open keeps the content of the open file for its reader. This is the case of a job file,
    /// which CodeFile opens with FileShare.Read and the FileBufferSize of DCS (CodeFile.cs:69, DuetControlServer/Settings.cs:294) and reads
    /// until the job ends. Both upload endpoints write name + ".part" and move it over the file (RepRapFirmwareEndpoints.cs:258-284,
    /// MachineEndpoints.cs:269-279); rename(2) gives the name to the new file and leaves the open handle on the old one. Before, rr_upload
    /// truncated the file in place (FileMode.Create): nothing refuses that open on Linux, and the reader went on at its byte offset inside
    /// the new content, so a running job executed the rest of another file from an arbitrary offset, or ended early if the new file was
    /// shorter. RRF in standalone mode does not replace an open file: MassStorage::Rename refuses to delete it (MassStorage.cpp:1232-1238,
    /// "Cannot delete file %s because it is open" at :697-723), so the upload stays in name + ".part"; the reply is still {"err":0},
    /// because FinishUpload does not check the result of the rename (UploadingNetworkResponder.cpp:128, HttpResponder.cpp:613)
    /// </summary>
    [TestCase("rr_upload")]
    [TestCase("machine/file")]
    public async Task UploadKeepsContentOfOpenFile(string endpoint)
    {
        string file = Path.Combine(Dcs.BaseDirectory, "gcodes", "open.g");
        string original = string.Concat(Enumerable.Range(0, 5000).Select(i => $"G1 X{i} ; old\n"));
        await File.WriteAllTextAsync(file, original);
        using HttpClient client = CreateClient(0);
        string key = await ConnectAsync(client);

        // Read past the 32 KiB buffer of the job reader, so that its next read goes to the file again
        const int bytesRead = 40000;
        await using FileStream reader = new(file, FileMode.Open, FileAccess.Read, FileShare.Read, 32768);
        byte[] head = new byte[bytesRead];
        await reader.ReadExactlyAsync(head);
        Assert.That(Encoding.ASCII.GetString(head), Is.EqualTo(original[..bytesRead]));

        byte[] body = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, 6000).Select(i => $"G0 Z{i} ; new\n")));
        if (endpoint == "rr_upload")
        {
            using HttpResponseMessage response = await SendAsync(client, HttpMethod.Post, $"rr_upload?name=0:/gcodes/open.g&crc32={RequestFuzz.Crc32(body):x8}", key, new ByteArrayContent(body));
            Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("{\"err\":0}"));
        }
        else
        {
            using HttpResponseMessage response = await SendAsync(client, HttpMethod.Put, "machine/file/" + Uri.EscapeDataString("0:/gcodes/open.g"), key, new ByteArrayContent(body));
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        }

        using (StreamReader rest = new(reader, Encoding.ASCII))
        {
            Assert.That(await rest.ReadToEndAsync(), Is.EqualTo(original[bytesRead..]), "The reader of the open file got other content");
        }
        Assert.That(await File.ReadAllBytesAsync(file), Is.EqualTo(body), "The file was not replaced");
        Assert.That(File.Exists(file + ".part"), Is.False, "The partial file was left behind");
    }

    /// <summary>
    /// rr_connect reports a session timeout of 8000 ms whatever the DWS setting is (RepRapFirmwareEndpoints.cs:112). The RRF HTTP request
    /// docs define sessionTimeout as the idle timeout before a client is removed again, and DWS removes sessions after Settings.SessionTimeout
    /// (SessionExpiry.cs:28), 3000 ms in this fixture. A client that relies on the reported value loses its session
    /// </summary>
    [Test]
    [Explicit("Bug: rr_connect reports sessionTimeout 8000 instead of the configured SessionTimeout")]
    public async Task RrConnectReportsConfiguredSessionTimeout()
    {
        using HttpClient client = CreateClient(0);
        using JsonDocument json = JsonDocument.Parse(await client.GetStringAsync("rr_connect?password=reprap"));
        Assert.That(json.RootElement.GetProperty("sessionTimeout").GetInt32(), Is.EqualTo(3000));
    }

    /// <summary>
    /// rr_gcode answers {"bufferSpace":255,"err":0} (RepRapFirmwareEndpoints.cs:182). RRF answers {"buff":N} (HttpResponder.cpp:566) and the
    /// RRF HTTP request docs say "Returns {"buff": bufferSpace}"; DuetHttpClient reads "buff" too (GcodeReply.cs), so its PollConnector
    /// takes 0 bytes of buffer space and throws "G-code buffer is full" (PollConnector.cs:788-792)
    /// </summary>
    [Test]
    [Explicit("Deviation: rr_gcode reports bufferSpace instead of buff")]
    public async Task RrGcodeReportsBuff()
    {
        using HttpClient client = CreateClient(0);
        using JsonDocument json = JsonDocument.Parse(await client.GetStringAsync("rr_gcode?gcode=M115"));
        Assert.That(json.RootElement.TryGetProperty("buff", out JsonElement buff) && buff.GetInt32() > 0, Is.True, json.RootElement.GetRawText());
    }

    /// <summary>
    /// rr_disconnect answers 204 without content (RepRapFirmwareEndpoints.cs:154). The RRF HTTP request docs say it returns {"err": code},
    /// 0 if the session was removed, and RRF does so (HttpResponder.cpp:551-553)
    /// </summary>
    [Test]
    [Explicit("Deviation: rr_disconnect returns 204 instead of {\"err\":0}")]
    public async Task RrDisconnectReturnsErr()
    {
        using HttpClient client = CreateClient(0);
        await client.GetStringAsync("rr_connect?password=reprap");
        using HttpResponseMessage response = await client.GetAsync("rr_disconnect");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("{\"err\":0}"));
    }

    /// <summary>
    /// Every successful rr_connect adds another session for the IP address of the client (RepRapFirmwareEndpoints.cs:88-89). RRF keeps one
    /// IP-based session per address ("Don't register a second IP-based HTTP session", HttpResponder.cpp:803-808), and the RRF HTTP request
    /// docs say that further rr_connect calls return err 0 without creating a new session. In DWS the extra sessions show up as user sessions
    /// in DCS and cache every message (SessionStorage.cs:138-147) until they expire, while requests only ever use the first one
    /// </summary>
    [Test]
    [Explicit("Deviation: rr_connect adds another IP session for the same client")]
    public async Task RrConnectKeepsOneIpSession()
    {
        await SetPasswordAsync("secret");
        using HttpClient client = CreateClient(0);
        for (int i = 0; i < 3; i++)
        {
            using JsonDocument json = JsonDocument.Parse(await client.GetStringAsync("rr_connect?password=secret"));
            Assert.That(json.RootElement.GetProperty("err").GetInt32(), Is.Zero);
        }
        Assert.That(await GetUserSessionsAsync(), Has.Length.EqualTo(1));
    }

    /// <summary>
    /// rr_delete passes recursive=yes on (upstream 5130ca43), as the RRF HTTP request docs say: "recursive (optional): Set this to yes to delete
    /// the directory recursively if applicable. Defaults to no (requires 3.5b3 and newer)", and as RRF does (HttpResponder.cpp:612-617).
    /// Before, it deleted directories only when they were empty. The root of the SD card stays refused (SdRootDeletionTests.RootCannotBeDeleted)
    /// </summary>
    [Test]
    public async Task RrDeleteDeletesRecursively()
    {
        string directory = Path.Combine(Dcs.BaseDirectory, "gcodes", "tree");
        Directory.CreateDirectory(Path.Combine(directory, "sub"));
        await File.WriteAllTextAsync(Path.Combine(directory, "sub", "file.g"), "G1 X1\n");
        using HttpClient client = CreateClient(0);
        string key = await ConnectAsync(client);

        using HttpResponseMessage response = await SendAsync(client, HttpMethod.Get, "rr_delete?name=0:/gcodes/tree&recursive=yes", key);
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("{\"err\":0}"));
        Assert.That(Directory.Exists(directory), Is.False);
    }

    /// <summary>
    /// POST /machine/file/move reads the form before its try block (MachineEndpoints.cs:397), so a body that is no valid form, e.g. one with
    /// another content type or a NUL character, ends in an unhandled exception that Kestrel answers with 500 and logs as error. All other
    /// handlers report such errors through EndpointHelper.HandleDcsExceptionAsync
    /// </summary>
    [Test]
    [Explicit("Bug: POST /machine/file/move throws an unhandled exception for an invalid form")]
    public async Task MoveWithInvalidFormIsHandled()
    {
        using HttpClient client = CreateClient(0);
        string key = await ConnectAsync(client);
        int logStart = Dws.Log.Count;

        using (HttpResponseMessage response = await SendAsync(client, HttpMethod.Post, "machine/file/move", key, new StringContent("from=a&to=b")))
        {
            Assert.That(response.StatusCode, Is.Not.EqualTo(HttpStatusCode.NoContent));
        }
        using (HttpResponseMessage response = await SendAsync(client, HttpMethod.Post, "machine/file/move", key, new FormUrlEncodedContent([new("from", "0:/gcodes/a\0"), new("to", "0:/gcodes/b")])))
        {
            Assert.That(response.StatusCode, Is.Not.EqualTo(HttpStatusCode.NoContent));
        }
        Assert.That(Dws.Log.Since(logStart).Where(e => e.IsUnhandledException), Is.Empty);
    }

    /// <summary>
    /// PUT /machine/directory and PUT /machine/file put HttpUtility.UrlPathEncode(name) into the Location header of the 201 response
    /// (MachineEndpoints.cs:294 and 504). UrlPathEncode leaves everything after a question mark as it is, so a name with a question mark
    /// followed by a non-ASCII character makes Kestrel throw when it sets the header: the directory is created, but the client gets a 500 and
    /// DWS logs an unhandled exception. The DSF REST API wiki page documents "201: Directory created"
    /// </summary>
    [Test]
    [Explicit("Bug: the Location header of PUT /machine/directory and /machine/file throws for a name with '?' and a non-ASCII character")]
    public async Task CreatedLocationIsEncoded()
    {
        using HttpClient client = CreateClient(0);
        string key = await ConnectAsync(client);
        int logStart = Dws.Log.Count;

        using (HttpResponseMessage response = await SendAsync(client, HttpMethod.Put, "machine/directory/" + Uri.EscapeDataString("0:/gcodes/what?ä"), key))
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        }
        using (HttpResponseMessage response = await SendAsync(client, HttpMethod.Put, "machine/file/" + Uri.EscapeDataString("0:/gcodes/what?ö.g"), key, new StringContent("G1 X1\n")))
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        }
        Assert.That(Dws.Log.Since(logStart).Where(e => e.IsUnhandledException), Is.Empty);
    }

    /// <summary>
    /// A literal %2F in a file name reaches the handlers of /machine/file, /machine/fileinfo and /machine/directory as a path separator. DWC
    /// encodes the whole path (encodeURIComponent, @duet3d/connectors RestConnector.js:551, 587), so the name "%2F" arrives as "%252F". Kestrel
    /// decodes %25 but leaves %2F encoded, so the route parameter holds "%2F", which EndpointHelper.RestorePathSeparators then turns into "/"
    /// (EndpointHelper.cs:45, called at MachineEndpoints.cs:216, 252, 319, 357, 475, 505). The file cannot be downloaded, and a recursive
    /// delete of a directory named "%2F", which the DWC file list sends for every directory (FileList.vue:1081-1082), deletes the directory
    /// it is in. rr_download takes the name from the query, which is decoded once, and finds the file. The REST API wiki page does not say
    /// how {filename} is encoded; OpenAPI.yaml declares it a path parameter
    /// </summary>
    [Test]
    [Explicit("Bug: a literal %2F in a file name on a /machine path is taken as a path separator")]
    public async Task LiteralPercent2FStaysInTheName()
    {
        string directory = Path.Combine(Dcs.BaseDirectory, "gcodes", "percent");
        Directory.CreateDirectory(Path.Combine(directory, "%2F"));
        await File.WriteAllTextAsync(Path.Combine(directory, "a%2Fb.g"), "G1 X1\n");
        await File.WriteAllTextAsync(Path.Combine(directory, "keep.g"), "keep");
        using HttpClient client = CreateClient(0);
        string key = await ConnectAsync(client);

        try
        {
            string reference;
            using (HttpResponseMessage response = await SendAsync(client, HttpMethod.Get, "rr_download?name=" + Uri.EscapeDataString("0:/gcodes/percent/a%2Fb.g"), key))
            {
                reference = await response.Content.ReadAsStringAsync();
            }

            HttpStatusCode downloadStatus;
            string download;
            using (HttpResponseMessage response = await SendAsync(client, HttpMethod.Get, "machine/file/" + Uri.EscapeDataString("0:/gcodes/percent/a%2Fb.g"), key))
            {
                downloadStatus = response.StatusCode;
                download = await response.Content.ReadAsStringAsync();
            }

            HttpStatusCode deleteStatus;
            using (HttpResponseMessage response = await SendAsync(client, HttpMethod.Delete, "machine/file/" + Uri.EscapeDataString("0:/gcodes/percent/%2F") + "?recursive=true", key))
            {
                deleteStatus = response.StatusCode;
            }

            Assert.Multiple(() =>
            {
                Assert.That(reference, Is.EqualTo("G1 X1\n"), "rr_download of the same name");
                Assert.That(downloadStatus, Is.EqualTo(HttpStatusCode.OK), $"GET /machine/file: {download}");
                Assert.That(download, Is.EqualTo("G1 X1\n"));
                Assert.That(deleteStatus, Is.EqualTo(HttpStatusCode.NoContent));
                Assert.That(Directory.Exists(Path.Combine(directory, "%2F")), Is.False, "The directory %2F is still there");
                Assert.That(File.Exists(Path.Combine(directory, "keep.g")), Is.True, "Deleting the directory %2F deleted the directory it is in");
            });
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    /// <summary>
    /// RFC 6455 section 5.5.1: "If an endpoint receives a Close frame and did not previously send a Close frame, the endpoint MUST send a
    /// Close frame in response". When the client closes WS /machine, ReadFromClient only leaves its loop (WebSocketEndpoint.cs:283-287) and
    /// the socket is disposed without a close frame, so the client sees an abnormal closure instead of the end of the closing handshake.
    /// The custom WebSocket endpoints do the same (CustomEndpointMiddleware.cs:156-160)
    /// </summary>
    [Test]
    [Explicit("Bug: DWS does not answer the close frame of a WebSocket client")]
    public async Task ClientCloseIsAnswered()
    {
        (System.Net.WebSockets.ClientWebSocket? webSocket, HttpStatusCode status) = await TryConnectWebSocketAsync(0, "machine");
        Assert.That(status, Is.EqualTo(HttpStatusCode.SwitchingProtocols));
        using (webSocket)
        {
            await ReceiveTextAsync(webSocket!);
            using System.Threading.CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
            Assert.That(async () => await webSocket!.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, null, cts.Token), Throws.Nothing);
            Assert.That(webSocket!.State, Is.EqualTo(System.Net.WebSockets.WebSocketState.Closed));
        }
    }

    /// <summary>
    /// When DWS stops, WS /machine is meant to close with 1001 "DWS is shutting down" (WebSocketEndpoint.cs:205 and 240-243). But a stop
    /// cancels both tasks of the connection, a cancelled task is not faulted, so Process does not rethrow (lines 223-227) and the socket is
    /// disposed without a close frame
    /// </summary>
    [Test]
    [Explicit("Bug: WS /machine is not closed with 'DWS is shutting down' when DWS stops")]
    public async Task ShutdownClosesTheSocket()
    {
        DwsHost dws = await DwsHost.StartAsync(Dcs.SocketPath!, Path.Combine(Dcs.BaseDirectory, "www"));
        try
        {
            using System.Net.WebSockets.ClientWebSocket webSocket = new();
            await webSocket.ConnectAsync(new Uri($"ws://{dws.BaseUri.Host}:{dws.BaseUri.Port}/machine"), default);
            await ReceiveTextAsync(webSocket);
            await webSocket.SendAsync(Encoding.UTF8.GetBytes("OK\n"), System.Net.WebSockets.WebSocketMessageType.Text, true, default);

            Task stop = dws.DisposeAsync().AsTask();
            using System.Threading.CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
            System.Net.WebSockets.WebSocketReceiveResult result = await webSocket.ReceiveAsync(new byte[1024], cts.Token);
            Assert.That(result.MessageType, Is.EqualTo(System.Net.WebSockets.WebSocketMessageType.Close));
            Assert.That(result.CloseStatus, Is.EqualTo(System.Net.WebSockets.WebSocketCloseStatus.EndpointUnavailable));
            Assert.That(result.CloseStatusDescription, Is.EqualTo("DWS is shutting down"));
            await stop;
        }
        finally
        {
            await dws.DisposeAsync();
        }
    }

    /// <summary>
    /// A custom endpoint in the rr_ namespace is served as /rr_{path} (HttpEndpoint.cs:29, ModelObserver.cs:93) also if a plugin registers it while
    /// DWS runs. Before upstream f6b24a7f2, ModelObserver rebuilt all endpoints as /machine/{namespace}/{path} when they changed
    /// </summary>
    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task RrEndpointRegisteredAtRuntime()
    {
        using DuetAPIClient.CommandConnection connection = new();
        await connection.ConnectAsync(Dcs.SocketPath!);
        int logStart = Dws.Log.Count;
        using DuetAPIClient.HttpEndpointUnixSocket endpoint = await connection.AddHttpEndpointAsync(DuetAPI.ObjectModel.HttpEndpointType.GET, DuetAPI.ObjectModel.HttpEndpoint.RepRapFirmwareNamespace, "custom");
        endpoint.OnEndpointRequestReceived += async (socket, request) =>
        {
            await request.ReadRequestAsync();
            await request.SendResponseAsync(200, "custom reply", DuetAPI.Commands.HttpResponseType.PlainText);
        };
        await WaitUntilAsync(() => Dws.Log.Since(logStart).Any(e => e.Message == "Registered HTTP endpoint GET/rr_custom"), "DWS did not register the endpoint");

        using HttpClient client = CreateClient(0);
        using HttpResponseMessage response = await client.GetAsync("rr_custom");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("custom reply"));
    }

    /// <summary>
    /// SessionStorage.MaintainSessions removes every expired session from DCS with an IPC connection of its own, all started at once
    /// (SessionStorage.cs:410 and 426-428). DCS listens with a backlog of 4 (DuetControlServer/Settings.cs:116, the same in
    /// pkg/common/duetcontrolserver/opt/dsf/conf/config.json) and accepts in a loop (IPC/Server.cs:98-101). When more connects arrive at
    /// once than the backlog holds before the loop accepts them, they fail with EAGAIN ("Resource temporarily unavailable"), DWS only logs
    /// "Failed to unregister expired user session" and the user sessions stay in sbc.dsf.userSessions for good. Whether that happens depends
    /// on how many sessions expire in the same pass: on the lab printer (DSF 3.7.0+mp.13, 4 cores, Backlog 4) 12 sessions created one after
    /// the other all left DCS again, but of 40 created in parallel 4 stayed in DCS with "Failed to unregister expired user session
    /// System.Net.Sockets.SocketException (11): Resource temporarily unavailable" in the DWS journal. In-process 12 sessions are enough,
    /// with a backlog of 64 (DSF_TEST_DCS_BACKLOG) none stay. This uses the real SessionExpiry service with the 3 s timeout of the fixture
    /// </summary>
    [TestCase(12)]
    [TestCase(32)]
    [Explicit("Bug: expired sessions stay in DCS when more than the IPC backlog expire at once")]
    public async Task ExpiredSessionsAreRemovedFromDcs(int numSessions)
    {
        using HttpClient client = CreateClient(0);
        int logStart = Dws.Log.Count;
        for (int i = 0; i < numSessions; i++)
        {
            await ConnectAsync(client);
        }
        Assert.That(await GetUserSessionsAsync(), Has.Length.EqualTo(numSessions + 1), "the sessions plus the IP session of the first request");

        // Wait for the expiry without touching the sessions, then for the background removals
        string category = typeof(DuetWebServer.Singletons.SessionStorage).FullName!;
        await WaitUntilAsync(() => Dws.Log.Since(logStart).Count(e => e.Category == category && e.Message.EndsWith(" expired")) == numSessions + 1, "The sessions did not expire", TimeSpan.FromSeconds(10));
        DateTime end = DateTime.Now.AddSeconds(3);
        while ((await GetUserSessionsAsync()).Length > 0 && DateTime.Now < end)
        {
            await Task.Delay(10);
        }
        int failed = Dws.Log.Since(logStart).Count(e => e.Category == category && e.Message == "Failed to unregister expired user session");
        Assert.That(await GetUserSessionsAsync(), Is.Empty, $"Expired sessions are still in the DCS object model, {failed} removals failed");
    }
}
