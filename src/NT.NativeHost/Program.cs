using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

internal static class Program
{
    const int Max = 65536;
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint processId);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(uint processId);
    /// <summary>The browser (foreground) started this host, so the host may pass the right to take the foreground to the app process that will show the options dialog.</summary>
    static void AllowAppForeground(NamedPipeClientStream pipe)
    {
        try { if (GetNamedPipeServerProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid) && pid != 0) AllowSetForegroundWindow(pid); } catch { }
    }
    internal record Config(string ExtensionId, string? AppPath, string? FirefoxExtensionId = null);
    private static bool IsValidCaller(string[] args, Config config)
    {
        if (args.Length < 1) return false;
        string caller = args[0];
        if (config.ExtensionId.Length == 32 && !config.ExtensionId.Any(c => c < 'a' || c > 'p'))
        {
            if (caller == $"chrome-extension://{config.ExtensionId}/") return true;
        }
        string ffId = string.IsNullOrWhiteSpace(config.FirefoxExtensionId) ? "neodm@unlimitedera.com" : config.FirefoxExtensionId;
        if (string.Equals(caller, ffId, StringComparison.OrdinalIgnoreCase)) return true;

        if (Path.IsPathFullyQualified(caller))
        {
            string fullCaller = Path.GetFullPath(caller);
            string baseDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? callerDir = Path.GetDirectoryName(fullCaller)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fileName = Path.GetFileName(fullCaller);
            bool isExpectedManifest =
                string.Equals(fileName, "com.ndm.bridge.firefox.json", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, "com.nt.bridge.firefox.json", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, "com.ndm.bridge.json", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, "com.nt.bridge.json", StringComparison.OrdinalIgnoreCase);
            if (isExpectedManifest && string.Equals(callerDir, baseDir, StringComparison.OrdinalIgnoreCase))
            {
                return args.Length < 2 || string.Equals(args[1], ffId, StringComparison.OrdinalIgnoreCase);
            }
        }
        return false;
    }
    static async Task<int> Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--self-test") return await SelfTest();
        try
        {
            var config = JsonSerializer.Deserialize<Config>(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "bridge-config.json")), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidDataException();
            if (!IsValidCaller(args, config)) return 2;
            using var input = Console.OpenStandardInput(); using var output = Console.OpenStandardOutput();
            while (true)
            {
                byte[]? request;
                try { request = await ReadFrame(input); } catch { await WriteFrame(output, Error("Invalid or oversized native frame")); return 3; }
                if (request == null) return 0;
                byte[] reply;
                try { reply = await Handle(request, config, pending: frame => WriteFrame(output, frame)); }
                catch { reply = Error("Bridge unavailable or request rejected; browser download remains available"); }
                await WriteFrame(output, reply);
            }
        }
        catch (Exception ex) { LogNativeError("Main", ex); return 1; } // Never emit diagnostics or secrets on stdout.
    }
    static void LogNativeError(string source, Exception ex)
    {
        try
        {
            string stateDir = Environment.GetEnvironmentVariable("NT_STATE_DIR")
                           ?? Environment.GetEnvironmentVariable("NDM_STATE_DIR")
                           ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "N&T");
            Directory.CreateDirectory(stateDir);
            string logPath = Path.Combine(stateDir, "native-host-errors.log");
            if (File.Exists(logPath) && new FileInfo(logPath).Length > 256 * 1024)
                File.Move(logPath, logPath + ".bak", overwrite: true);
            File.AppendAllText(logPath, $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC] [{source}] {ex.GetType().Name}: {ex.Message}\n");
        }
        catch { }
    }
    static byte[] Error(string text) => JsonSerializer.SerializeToUtf8Bytes(new { ok = false, error = text });
    internal static async Task<byte[]?> ReadFrame(Stream input)
    {
        byte[] header = new byte[4];
        int first = await input.ReadAsync(header.AsMemory(0, 4));
        if (first == 0) return null;
        await input.ReadExactlyAsync(header.AsMemory(first, 4-first));
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length == 0 || length > Max) throw new InvalidDataException();
        byte[] payload = new byte[(int)length]; await input.ReadExactlyAsync(payload); return payload;
    }
    internal static async Task WriteFrame(Stream output, byte[] payload)
    {
        byte[] header = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);
        await output.WriteAsync(header); await output.WriteAsync(payload); await output.FlushAsync();
    }
    static string Field(JsonElement root, string name, int max = 16384)
    {
        if (!root.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null) return "";
        if (field.ValueKind != JsonValueKind.String) throw new InvalidDataException();
        var value = field.GetString()!; if (value.Length > max || value.Any(char.IsControl)) throw new InvalidDataException(); return value;
    }
    static bool Http(string value) => Uri.TryCreate(value, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https") && !string.IsNullOrEmpty(u.Host) && string.IsNullOrEmpty(u.UserInfo);
    /// <summary>Sent to the extension every <see cref="PendingInterval"/> while the app's dialog waits for the user: "NeoDM is alive, still deciding". Only sent to
    /// extensions that asked for it (<c>keepAlive:true</c> in the request); an older extension gets exactly one reply frame as before.</summary>
    internal static readonly byte[] PendingFrame = Encoding.UTF8.GetBytes("{\"pending\":true}");
    internal static TimeSpan PendingInterval = TimeSpan.FromSeconds(15);
    static async Task<JsonElement> SendControlToPipeAsync(byte[] payload, Config config, string pipeName)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { using var first = CancellationTokenSource.CreateLinkedTokenSource(ct); first.CancelAfter(300); await pipe.ConnectAsync(first.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var app = config.AppPath ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../app/NT.exe"));
            if (!Path.IsPathFullyQualified(app) || !File.Exists(app)) throw new FileNotFoundException();
            Process.Start(new ProcessStartInfo(app) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(app)! });
            await pipe.ConnectAsync(ct);
        }
        AllowAppForeground(pipe);
        await pipe.WriteAsync(payload, ct);
        await pipe.WriteAsync(new byte[] { 10 }, ct);
        await pipe.FlushAsync(ct);

        var buffer = new MemoryStream();
        byte[] one = new byte[1];
        while (true)
        {
            int n = await pipe.ReadAsync(one, ct);
            if (n == 0) throw new EndOfStreamException();
            if (one[0] == 10) break;
            if (buffer.Length >= Max) throw new InvalidDataException();
            buffer.WriteByte(one[0]);
        }
        using var replyDoc = JsonDocument.Parse(buffer.ToArray());
        return replyDoc.RootElement.Clone();
    }

    static async Task<byte[]> Handle(byte[] message, Config config, string pipeName = "NT.Downloads", Func<byte[], Task>? pending = null)
    {
        using var doc = JsonDocument.Parse(message); var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        if (root.TryGetProperty("action", out var action) && action.GetString() == "ping") return JsonSerializer.SerializeToUtf8Bytes(new { ok = true, host = "com.ndm.bridge", keepAlive = true });
        if (root.TryGetProperty("action", out var batchAction) && batchAction.GetString() == "import-batch")
        {
            if (!root.TryGetProperty("urls", out var urlsArray) || urlsArray.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
            var validUrls = new List<string>();
            foreach (var el in urlsArray.EnumerateArray())
            {
                var u = el.GetString();
                if (!string.IsNullOrEmpty(u) && Http(u) && validUrls.Count < 500) validUrls.Add(u);
            }
            string refUrl = Field(root, "referer");
            if (refUrl.Length > 0 && !Http(refUrl)) refUrl = "";
            string batchCookie = Field(root, "cookie", 32768);
            byte[] batchPayload = JsonSerializer.SerializeToUtf8Bytes(new { action = "import-batch", value = string.Join("\n", validUrls), referer = refUrl, cookie = batchCookie });
            if (batchPayload.Length >= Max) throw new InvalidDataException();

            var appReply = await SendControlToPipeAsync(batchPayload, config, pipeName);
            bool okApp = appReply.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            if (!okApp)
            {
                string errMsg = appReply.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String
                    ? errEl.GetString()!
                    : "The running instance could not accept the batch.";
                return Error(errMsg);
            }
            return JsonSerializer.SerializeToUtf8Bytes(new { ok = true, count = validUrls.Count });
        }
        if (root.TryGetProperty("action", out var batchChunkAction) && batchChunkAction.GetString() == "batch-chunk")
        {
            string batchId = Field(root, "batchId", 64);
            if (string.IsNullOrEmpty(batchId) || !root.TryGetProperty("chunkIndex", out var idxEl) || !root.TryGetProperty("totalChunks", out var totalEl) || !root.TryGetProperty("isLastChunk", out var lastEl))
                throw new InvalidDataException();

            int chunkIndex = idxEl.GetInt32();
            int totalChunks = totalEl.GetInt32();
            bool isLastChunk = lastEl.GetBoolean();
            if (chunkIndex < 0 || totalChunks < 1 || chunkIndex >= totalChunks) throw new InvalidDataException();

            if (!root.TryGetProperty("urls", out var urlsArray) || urlsArray.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
            var validUrls = new List<string>();
            foreach (var el in urlsArray.EnumerateArray())
            {
                var u = el.GetString();
                if (!string.IsNullOrEmpty(u) && Http(u) && validUrls.Count < 500) validUrls.Add(u);
            }

            string refUrl = Field(root, "referer");
            if (refUrl.Length > 0 && !Http(refUrl)) refUrl = "";
            string chunkCookie = Field(root, "cookie", 32768);

            byte[] chunkPayload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                action = "batch-chunk",
                batchId,
                chunkIndex,
                totalChunks,
                isLastChunk,
                referer = refUrl,
                cookie = chunkCookie,
                urls = validUrls
            });
            if (chunkPayload.Length >= Max) throw new InvalidDataException();

            var appReply = await SendControlToPipeAsync(chunkPayload, config, pipeName);
            bool okApp = appReply.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            if (!okApp)
            {
                string errMsg = appReply.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String
                    ? errEl.GetString()!
                    : "The running instance could not accept this batch chunk.";
                return Error(errMsg);
            }
            return JsonSerializer.SerializeToUtf8Bytes(new { ok = true, batchId, chunkIndex, isLastChunk, count = validUrls.Count });
        }
        if (root.TryGetProperty("method", out var method) && method.GetString() != "GET") throw new InvalidDataException();
        string url = Field(root,"url"), fileName = Field(root,"fileName",255), referer = Field(root,"referer"), cookie = Field(root,"cookie",32768), mime = Field(root,"mime",100);
        bool keepAlive = pending != null && root.TryGetProperty("keepAlive", out var ka) && ka.ValueKind == JsonValueKind.True;
        if (!Http(url) || (referer.Length > 0 && !Http(referer))) throw new InvalidDataException();
        if (fileName.IndexOfAny(new[] {'/','\\',':','<','>','"','|','?','*'}) >= 0 || fileName is "." or "..") throw new InvalidDataException();
        if (mime.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(mime, @"^[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*/[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*$")) throw new InvalidDataException();
        // mime is optional: older extensions never send it and the app receives exactly the four original fields then.
        byte[] payload = mime.Length > 0 ? JsonSerializer.SerializeToUtf8Bytes(new {url,fileName,referer,cookie,mime}) : JsonSerializer.SerializeToUtf8Bytes(new {url,fileName,referer,cookie});
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)); var ct = deadline.Token;
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { using var first = CancellationTokenSource.CreateLinkedTokenSource(ct); first.CancelAfter(300); await pipe.ConnectAsync(first.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var app = config.AppPath ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../app/NT.exe"));
            if (!Path.IsPathFullyQualified(app) || !File.Exists(app)) throw new FileNotFoundException();
            Process.Start(new ProcessStartInfo(app) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(app)! });
            await pipe.ConnectAsync(ct);
        }
        AllowAppForeground(pipe);
        // The app shows an options dialog and replies only after the user decides. A keep-alive extension waits without a limit while the app stays
        // connected (pending frames tell it so); a failed app connection (pipe closed / error) ends the wait at once. Older extensions: 320 s, one reply.
        using var decision = new CancellationTokenSource(keepAlive ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(320)); var rt = decision.Token;
        await pipe.WriteAsync(payload, rt); await pipe.WriteAsync(new byte[] {10}, rt); await pipe.FlushAsync(rt);
        async Task<MemoryStream> ReadReply()
        {
            var buffer = new MemoryStream(); byte[] one = new byte[1];
            while (true) { int n = await pipe.ReadAsync(one, rt); if (n == 0) throw new EndOfStreamException(); if (one[0] == 10) break; if (buffer.Length >= Max) throw new InvalidDataException(); buffer.WriteByte(one[0]); }
            return buffer;
        }
        var read = ReadReply();
        while (keepAlive)
        {
            if (await Task.WhenAny(read, Task.Delay(PendingInterval)) == read) break;
            await pending!(PendingFrame);
        }
        using var response = await read;
        var bytes = response.ToArray(); using var result = JsonDocument.Parse(bytes); var r = result.RootElement;
        if (!r.TryGetProperty("ok", out var ok) || (ok.ValueKind != JsonValueKind.True && ok.ValueKind != JsonValueKind.False)) throw new InvalidDataException();
        if (ok.GetBoolean()) { if (!r.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString())) throw new InvalidDataException(); }
        else if (!r.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.String) throw new InvalidDataException();
        return bytes; // Preserve the application's acknowledgement JSON exactly.
    }
    static async Task<int> SelfTest()
    {
        var payload = Encoding.UTF8.GetBytes("{\"ok\":true,\"id\":\"α\"}"); using var stream = new MemoryStream(); await WriteFrame(stream,payload); stream.Position=0;
        if (!(await ReadFrame(stream))!.SequenceEqual(payload) || await ReadFrame(stream) != null) return 1;
        foreach (var bytes in new[] {new byte[]{0,0,0,0}, new byte[]{1,0,1,0}, new byte[]{1,0}, new byte[]{2,0,0,0,1}})
        { try { await ReadFrame(new MemoryStream(bytes)); return 1; } catch (Exception e) when (e is InvalidDataException or EndOfStreamException) {} }
        foreach (string expected in new[] { "{\"ok\":true, \"id\":\"saved\"}", "{\"ok\":false,\"error\":\"disk full\"}" })
        {
            string name = "NT.SelfTest." + Guid.NewGuid().ToString("N");
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var serve = Task.Run(async () => {
                await server.WaitForConnectionAsync();
                using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, true);
                var line = await reader.ReadLineAsync(); using var request = JsonDocument.Parse(line!);
                var r = request.RootElement;
                if (r.GetProperty("url").GetString() != "https://example.org/a" || r.GetProperty("cookie").GetString() != "test=1" || r.EnumerateObject().Count() != 4) throw new InvalidDataException();
                await server.WriteAsync(Encoding.UTF8.GetBytes(expected + "\n")); await server.FlushAsync();
            });
            var actual = await Handle(Encoding.UTF8.GetBytes("{\"url\":\"https://example.org/a\",\"cookie\":\"test=1\"}"), new Config("hohmmojlhbkelkobobpkochpdempcihd", null), name);
            await serve;
            if (Encoding.UTF8.GetString(actual) != expected) return 1;
        }
        {
            // Optional browser file name + mime are forwarded; malformed ones are rejected before anything reaches the app.
            string name = "NT.SelfTest." + Guid.NewGuid().ToString("N");
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var serve = Task.Run(async () => {
                await server.WaitForConnectionAsync();
                using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, true);
                using var request = JsonDocument.Parse((await reader.ReadLineAsync())!);
                var r = request.RootElement;
                if (r.GetProperty("fileName").GetString() != "tool.zip" || r.GetProperty("mime").GetString() != "application/zip") throw new InvalidDataException();
                await server.WriteAsync(Encoding.UTF8.GetBytes("{\"ok\":true,\"id\":\"m\"}" + (char)10)); await server.FlushAsync();
            });
            await Handle(Encoding.UTF8.GetBytes("{\"url\":\"https://example.org/a\",\"fileName\":\"tool.zip\",\"mime\":\"application/zip\"}"), new Config("hohmmojlhbkelkobobpkochpdempcihd", null), name);
            await serve;
            foreach (var bad in new[] { "{\"url\":\"https://example.org/a\",\"mime\":\"not a mime\"}", "{\"url\":\"https://example.org/a\",\"mime\":\"" + new string('a', 101) + "/b\"}", "{\"url\":\"https://example.org/a\",\"fileName\":\"a/b.zip\"}", "{\"url\":\"https://example.org/a\",\"mime\":5}" })
            { try { await Handle(Encoding.UTF8.GetBytes(bad), new Config("hohmmojlhbkelkobobpkochpdempcihd", null), "NT.SelfTest.none"); return 1; } catch (InvalidDataException) { } }
        }
        {
            // Keep-alive: a slow decision yields pending frames, then the app's real reply; without keepAlive the reply is a single frame and nothing else.
            var saved = PendingInterval; PendingInterval = TimeSpan.FromMilliseconds(40);
            try
            {
                foreach (var asked in new[] { true, false })
                {
                    string name = "NT.SelfTest." + Guid.NewGuid().ToString("N");
                    using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    var serve = Task.Run(async () => {
                        await server.WaitForConnectionAsync();
                        using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, true);
                        using var request = JsonDocument.Parse((await reader.ReadLineAsync())!);
                        if (request.RootElement.EnumerateObject().Count() != 4) throw new InvalidDataException(); // keepAlive is never forwarded to the app
                        await Task.Delay(400);
                        await server.WriteAsync(Encoding.UTF8.GetBytes("{\"ok\":true,\"id\":\"slow\"}" + (char)10)); await server.FlushAsync();
                    });
                    var frames = new List<string>();
                    var request2 = "{\"url\":\"https://example.org/a\",\"cookie\":\"test=1\"" + (asked ? ",\"keepAlive\":true" : "") + "}";
                    var final = await Handle(Encoding.UTF8.GetBytes(request2), new Config("hohmmojlhbkelkobobpkochpdempcihd", null), name, f => { frames.Add(Encoding.UTF8.GetString(f)); return Task.CompletedTask; });
                    await serve;
                    if (Encoding.UTF8.GetString(final) != "{\"ok\":true,\"id\":\"slow\"}") return 1;
                    if (asked ? frames.Count < 3 || frames.Any(f => f != "{\"pending\":true}") : frames.Count != 0) return 1;
                }
                {
                    // The app goes away while the user is deciding: the wait ends with an error instead of hanging.
                    string name = "NT.SelfTest." + Guid.NewGuid().ToString("N");
                    using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    var serve = Task.Run(async () => { await server.WaitForConnectionAsync(); await Task.Delay(150); server.Dispose(); });
                    try { await Handle(Encoding.UTF8.GetBytes("{\"url\":\"https://example.org/a\",\"keepAlive\":true}"), new Config("hohmmojlhbkelkobobpkochpdempcihd", null), name, _ => Task.CompletedTask); return 1; }
                    catch (Exception e) when (e is EndOfStreamException or IOException) { }
                    await serve;
                }
            }
            finally { PendingInterval = saved; }
        }
        {
            // Caller validation: Chromium origin exact match, Firefox manifest in AppContext.BaseDirectory + origin, spoofed external paths rejected
            var cfg = new Config("hohmmojlhbkelkobobpkochpdempcihd", null, "neodm@unlimitedera.com");
            if (!IsValidCaller(new[] { "chrome-extension://hohmmojlhbkelkobobpkochpdempcihd/" }, cfg)) return 1;
            if (!IsValidCaller(new[] { Path.Combine(AppContext.BaseDirectory, "com.nt.bridge.firefox.json"), "neodm@unlimitedera.com" }, cfg)) return 1;
            if (IsValidCaller(new[] { @"C:\Users\Public\evil\com.nt.bridge.json" }, cfg)) return 1;
            if (IsValidCaller(new[] { Path.Combine(AppContext.BaseDirectory, "com.nt.bridge.firefox.json"), "evil@other.org" }, cfg)) return 1;
        }
        {
            // batch-chunk waits for pipe reply and propagates app failure
            string name = "NT.SelfTest." + Guid.NewGuid().ToString("N");
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var serve = Task.Run(async () => {
                await server.WaitForConnectionAsync();
                using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, true);
                _ = await reader.ReadLineAsync();
                await server.WriteAsync(Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"batch rejected\"}\n"));
                await server.FlushAsync();
            });
            var resp = await Handle(Encoding.UTF8.GetBytes("{\"action\":\"batch-chunk\",\"batchId\":\"b1\",\"chunkIndex\":0,\"totalChunks\":1,\"isLastChunk\":true,\"urls\":[\"https://example.org/a.bin\"]}"), new Config("hohmmojlhbkelkobobpkochpdempcihd", null), name);
            await serve;
            if (!Encoding.UTF8.GetString(resp).Contains("batch rejected", StringComparison.Ordinal)) return 1;
        }
        Console.Error.WriteLine("PASS keep-alive: pending frames only for extensions that ask, never forwarded, app hang-up ends the wait");
        Console.Error.WriteLine("PASS security & batch: caller path bound to host dir; batch actions wait for pipe reply");
        Console.Error.WriteLine("PASS framing: UTF-8, little-endian, EOF, zero/oversized/truncated frames; current-user pipe request and exact positive/negative ACK; optional fileName/mime forwarded, bad values rejected"); return 0;
    }
}
