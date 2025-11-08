using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using System.Text.RegularExpressions;

enum OutputFormat { Json, Xml }

record class AppConfig
{
    public int Port { get; init; } = 33211;
    public OutputFormat Format { get; init; } = OutputFormat.Json;
    public string OutputDirectory { get; init; } = "captures";

    public static AppConfig Load(string[] args)
    {
        var cfg = new AppConfig();

        // optional appsettings.json
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                using var doc = JsonDocument.Parse(json);

                if (doc.RootElement.TryGetProperty("port", out var p) && p.TryGetInt32(out var port))
                    cfg = cfg with { Port = port };

                if (doc.RootElement.TryGetProperty("format", out var f))
                {
                    var s = f.GetString()?.Trim().ToLowerInvariant();
                    if (s == "xml") cfg = cfg with { Format = OutputFormat.Xml };
                    if (s == "json") cfg = cfg with { Format = OutputFormat.Json };
                }

                if (doc.RootElement.TryGetProperty("outdir", out var o))
                {
                    var s = o.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) cfg = cfg with { OutputDirectory = s! };
                }
            }
        }
        catch { /* ignore malformed config */ }

        // CLI override
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var port):
                    cfg = cfg with { Port = port }; i++; break;
                case "--format" when i + 1 < args.Length:
                    var fmt = args[i + 1].Trim().ToLowerInvariant();
                    if (fmt == "xml") cfg = cfg with { Format = OutputFormat.Xml };
                    if (fmt == "json") cfg = cfg with { Format = OutputFormat.Json };
                    i++; break;
                case "--outdir" when i + 1 < args.Length:
                    cfg = cfg with { OutputDirectory = args[i + 1] }; i++; break;
            }
        }

        return cfg;
    }
}

record CaptureEntry
{
    public string? timestamp_utc { get; init; }
    public string? remote_endpoint { get; init; }
    public string? raw_text { get; init; }
    public string? raw_base64 { get; init; }
    public string? xml_tag { get; init; }
    public Dictionary<string,string>? parsed_sd { get; init; }
    public string? packet_b64 { get; init; }
    public string? packet_ascii { get; init; }
}

// very light tennis scorer driven by <ScoreId .../>
class TennisScorer
{
    // set -> (gamesA, gamesB)
    private readonly List<(int A, int B)> _sets = new();
    private (int A, int B) _points = (0, 0);
    private int _currentSet = 1;
    private int _currentGame = 1;
    private int _lastPointNumber = -1;
    private int _server = 1; // 1=A, 2=B

    public string PlayersA { get; set; } = "";
    public string PlayersB { get; set; } = "";

    public void ApplyScoreId(int setNumber, int gameNumber, int pointNumber, int serveNumber)
    {
        // Ensure sets list is large enough
        while (_sets.Count < setNumber) _sets.Add((0, 0));

        // New set?
        if (setNumber != _currentSet)
        {
            _currentSet = setNumber;
            _currentGame = 1;
            _points = (0, 0);
            _lastPointNumber = -1;
        }

        // New game?
        if (gameNumber != _currentGame)
        {
            // We don't know who won previous game from ScoreId alone, so
            // we advance nothing; we just resync to new game (this is a limitation
            // without decoding <Packet> winner bit).
            _currentGame = gameNumber;
            _points = (0, 0);
            _lastPointNumber = -1;
        }

        // PointNumber is monotonic within a game, but without winner we
        // cannot increment A or B specifically. We’ll just reflect point count
        // as “pA+pB = pointNumber-1” and map to 0/15/30/40/A? That isn’t accurate.
        // Therefore we only expose game/set counts from transitions; keep point
        // display as “unknown” unless we can infer later.
        _lastPointNumber = pointNumber;
        _server = serveNumber;
    }

    public string RenderScoreline()
    {
        // Games by set, like "6-4, 1-2"
        var setsText = string.Join(", ", _sets.Select(s => $"{s.A}–{s.B}"));
        if (string.IsNullOrEmpty(setsText)) setsText = "0–0";

        // Points unknown without winner info; show "(A serves)" to at least show server
        var serverTxt = _server == 1 ? "(A serves)" : "(B serves)";
        return $"{setsText} {serverTxt}".Trim();
    }

    // When we can’t deduce winners, leave games at 0; we still present set/game/serve from ScoreId.
}

class Program
{
    // Try to pull player names from visible ASCII when present.
    // Pattern aims for e.g. "R. COLLIGNON .... M. LAJAL"
    static readonly Regex PlayerRegex =
        new Regex(@"([A-Z]\.\s+[A-Z][A-Z]+)[^\S\r\n]+([A-Z]\.\s+[A-Z][A-Z]+)", RegexOptions.Compiled);

    // Extract <ScoreId .../> if present in raw_text
    static readonly Regex ScoreIdRegex =
        new Regex(@"<ScoreId\s+[^>]*SetNumber=""(?<s>\d+)""\s+GameNumber=""(?<g>\d+)""\s+PointNumber=""(?<p>\d+)""\s+ServeNumber=""(?<srv>\d+)""", RegexOptions.Compiled);

    static TennisScorer scorer = new TennisScorer();
    static string playersA = "";
    static string playersB = "";

    static async Task Main(string[] args)
    {
        var cfg = AppConfig.Load(args);
        Directory.CreateDirectory(cfg.OutputDirectory);

        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var listener = new TcpListener(IPAddress.Any, cfg.Port);
        listener.Start();
        Console.Error.WriteLine($"[INFO] Listening on 0.0.0.0:{cfg.Port} (outdir={cfg.OutputDirectory})");

        var tasks = new List<Task>();
        try
        {
            while (!cts.IsCancellationRequested)
            {
                if (!listener.Pending())
                {
                    await Task.Delay(25, cts.Token);
                    continue;
                }

                var client = await listener.AcceptTcpClientAsync(cts.Token);
                tasks.Add(HandleClientAsync(client, cfg, cts.Token));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FATAL] {ex}");
        }
        finally
        {
            listener.Stop();
            await Task.WhenAll(tasks);
            Console.Error.WriteLine("[INFO] Stopped.");
        }
    }

    static async Task HandleClientAsync(TcpClient client, AppConfig cfg, CancellationToken ct)
{
    var endpoint = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
    Console.Error.WriteLine($"[INFO] Client connected: {endpoint}");

        try
        {
            using (client)
            {
                using var ns = client.GetStream();          // <— sada je u bloku

                var buffer = new byte[16384];
                using var acc = new MemoryStream();
                var lastData = DateTime.UtcNow;

                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        if (!ns.DataAvailable)
                        {
                            if (acc.Length > 0 && (DateTime.UtcNow - lastData).TotalMilliseconds > 200)
                            {
                                await FlushFrameAsync(cfg, endpoint, acc.ToArray(), ct);
                                acc.SetLength(0);
                            }
                            await Task.Delay(15, ct);
                            continue;
                        }

                        int read = await ns.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                        if (read == 0) break;

                        lastData = DateTime.UtcNow;
                        acc.Write(buffer, 0, read);
                    }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[ERROR] Client {endpoint}: {ex.Message}");
                }

                if (acc.Length > 0)
                    await FlushFrameAsync(cfg, endpoint, acc.ToArray(), ct);
            }
        }
        finally
        {
            Console.Error.WriteLine($"[INFO] Client disconnected: {endpoint}");
        }
    }


    static (Dictionary<string,string>? attrs, string? packetB64) TryParseSDMatch(string raw)
    {
        // Pull the SDMatch open tag and attributes
        var m = Regex.Match(raw, @"<SDMatch\s+([^>]+)>");
        if (!m.Success) return (null, null);

        var attrText = m.Groups[1].Value;
        var attrs = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match kv in Regex.Matches(attrText, @"([A-Za-z0-9]+)=""([^""]*)"""))
            attrs[kv.Groups[1].Value] = kv.Groups[2].Value;

        // Pull inner <Packet>...</Packet>
        var pm = Regex.Match(raw, @"<Packet>(?<b64>.*?)</Packet>", RegexOptions.Singleline);
        var packet64 = pm.Success ? pm.Groups["b64"].Value.Trim() : null;

        return (attrs, packet64);
    }

    static string SafeUtf8(string raw)
    {
        try { return Encoding.UTF8.GetString(Encoding.Default.GetBytes(raw)); }
        catch { return raw; }
    }

    static string DecodePacketAscii(string? b64)
    {
        if (string.IsNullOrWhiteSpace(b64)) return "";
        try
        {
            var bytes = Convert.FromBase64String(b64);
            // The stream contains non-printables at the head; strip them for regex matching
            var ascii = Encoding.UTF8.GetString(bytes);
            // Fallback if invalid UTF-8 chunks:
            if (ascii.Count(c => c == '\uFFFD') > 10)
                ascii = Encoding.GetEncoding(28591).GetString(bytes); // ISO-8859-1
            return ascii;
        }
        catch
        {
            return "";
        }
    }

    static XDocument GetOrCreateDecodedDoc(string outdir)
    {
        var path = Path.Combine(outdir, $"{DateTime.UtcNow:yyyy-MM-dd}_decoded.xml");
        if (!File.Exists(path))
        {
            var doc = new XDocument(
                new XDeclaration("1.0", "utf-8", "yes"),
                new XElement("decodedFrames",
                    new XAttribute("date", DateTime.UtcNow.ToString("yyyy-MM-dd"))
                )
            );
            using var fs = File.Create(path);
            doc.Save(fs);
        }
        return XDocument.Load(path, LoadOptions.PreserveWhitespace);
    }

    static void SaveDecodedFrame(string outdir, XElement frame)
    {
        var path = Path.Combine(outdir, $"{DateTime.UtcNow:yyyy-MM-dd}_decoded.xml");
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var doc = GetOrCreateDecodedDoc(outdir);
                var root = doc.Element("decodedFrames")!;
                root.Add(frame);
                using var fs = File.Open(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                doc.Save(fs);
                return;
            }
            catch
            {
                Thread.Sleep(30);
            }
        }
    }

    static async Task FlushFrameAsync(AppConfig cfg, string endpoint, byte[] data, CancellationToken ct)
    {
        string rawText;
        try { rawText = Encoding.UTF8.GetString(data); }
        catch { rawText = Encoding.GetEncoding(28591).GetString(data); }

        // Try parse SDMatch + Packet
        var (attrs, packetB64) = TryParseSDMatch(rawText);

        string packetAscii = DecodePacketAscii(packetB64);

        // Try to extract players from ASCII when visible
        if (string.IsNullOrEmpty(playersA) || string.IsNullOrEmpty(playersB))
        {
            var pm = PlayerRegex.Match(packetAscii);
            if (pm.Success)
            {
                playersA = pm.Groups[1].Value.Trim();
                playersB = pm.Groups[2].Value.Trim();
                scorer.PlayersA = playersA;
                scorer.PlayersB = playersB;
            }
        }

        // Try to apply ScoreId if present
        var sm = ScoreIdRegex.Match(rawText);
        if (sm.Success)
        {
            if (int.TryParse(sm.Groups["s"].Value, out var s) &&
                int.TryParse(sm.Groups["g"].Value, out var g) &&
                int.TryParse(sm.Groups["p"].Value, out var p) &&
                int.TryParse(sm.Groups["srv"].Value, out var srv))
            {
                scorer.ApplyScoreId(s, g, p, srv);
            }
        }

        var entry = new CaptureEntry
        {
            timestamp_utc = DateTime.UtcNow.ToString("o"),
            remote_endpoint = endpoint,
            raw_text = rawText,
            raw_base64 = Convert.ToBase64String(data),
            xml_tag = attrs != null ? $"<SDMatch {string.Join(" ", attrs.Select(kv => $"{kv.Key}=\"{kv.Value}\""))}>" : null,
            parsed_sd = attrs,
            packet_b64 = packetB64,
            packet_ascii = packetAscii
        };

        // 1) Append raw capture (jsonl)
        var jsonPath = Path.Combine(cfg.OutputDirectory, $"{DateTime.UtcNow:yyyy-MM-dd}.jsonl");
        var json = JsonSerializer.Serialize(entry);
        await File.AppendAllTextAsync(jsonPath, json + Environment.NewLine, Encoding.UTF8, ct);

        // 2) Append raw xml (a thin wrapper with CDATA of the raw payload)
        var xmlPath = Path.Combine(cfg.OutputDirectory, $"{DateTime.UtcNow:yyyy-MM-dd}.xml");
        AppendXml(xmlPath, entry);

        // 3) Append decoded “frame” summary for quick consumption
        var tourId = attrs != null && attrs.TryGetValue("tId", out var t) ? t : "";
        var matchId = attrs != null && attrs.TryGetValue("mId", out var m) ? m : "";
        var courtId = attrs != null && attrs.TryGetValue("courtId", out var c) ? c : "";
        var courtName = attrs != null && attrs.TryGetValue("courtName", out var cn) ? cn : "Court";

        var frame = new XElement("frame",
            new XElement("timestamp_utc", DateTime.UtcNow.ToString("o")),
            new XElement("tourId", tourId),
            new XElement("matchId", matchId),
            new XElement("courtId", courtId),
            new XElement("courtName", courtName),
            new XElement("playerA", new XCData(playersA ?? "")),
            new XElement("playerB", new XCData(playersB ?? "")),
            new XElement("score", new XCData(sm.Success ? scorer.RenderScoreline() : "?"))
        );

        SaveDecodedFrame(cfg.OutputDirectory, frame);
    }

    static void AppendXml(string path, CaptureEntry entry)
    {
        if (!File.Exists(path))
        {
            var doc = new XDocument(
                new XDeclaration("1.0", "utf-8", "yes"),
                new XElement("frames",
                    new XAttribute("date", DateTime.UtcNow.ToString("yyyy-MM-dd"))
                )
            );
            using var fs = File.Create(path);
            doc.Save(fs);
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var doc = XDocument.Load(path, LoadOptions.PreserveWhitespace);
                var root = doc.Element("frames") ?? new XElement("frames");
                var frame = new XElement("frame",
                    new XElement("timestamp_utc", entry.timestamp_utc ?? ""),
                    new XElement("remote_endpoint", entry.remote_endpoint ?? ""),
                    new XElement("raw_payload", new XCData(entry.raw_text ?? "")),
                    new XElement("raw_base64", new XCData(entry.raw_base64 ?? "")),
                    new XElement("xml_tag", new XCData(entry.xml_tag ?? "")),
                    new XElement("packet_ascii", new XCData(entry.packet_ascii ?? ""))
                );
                root.Add(frame);
                doc.Element("frames")?.Add(frame);
                using var fs = File.Open(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                doc.Save(fs);
                return;
            }
            catch
            {
                Thread.Sleep(25);
            }
        }
    }
}
