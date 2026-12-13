using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using MelvorCalc;

// Melvor Idle 2 calculator: finds your save under %APPDATA%, decodes it and serves
// a calculator page at http://localhost:5178/ that re-reads the save every 30 seconds.

int port = 5178;
for (int i = 0; i < args.Length - 1; i++) if (args[i] == "--port") port = int.Parse(args[i + 1]);
bool noBrowser = args.Contains("--no-browser");
string? fixedFile = args.FirstOrDefault(a => a.EndsWith(".sav", StringComparison.OrdinalIgnoreCase));

string saveRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Games By Malcs", "Melvor Idle 2");

List<FileInfo> FindSaves()
{
    if (fixedFile != null) return [new FileInfo(fixedFile)];
    if (!Directory.Exists(saveRoot)) return [];
    return Directory.EnumerateFiles(saveRoot, "*.sav", SearchOption.AllDirectories)
        .Select(f => new FileInfo(f))
        .OrderByDescending(f => f.LastWriteTimeUtc)
        .ToList();
}

string html;
using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")!)
using (var sr = new StreamReader(s)) html = sr.ReadToEnd();

var json = new JsonSerializerOptions { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };

object LoadSave(string? wanted)
{
    var saves = FindSaves();
    if (saves.Count == 0) return new { error = fixedFile != null ? $"Could not find {Path.GetFileName(fixedFile)}." : @"No .sav files found under %APPDATA%\Games By Malcs\Melvor Idle 2." };
    var file = saves.FirstOrDefault(f => f.Name == wanted) ?? saves[0];
    // The game rewrites the .sav while running; fall back to its .bak if a read lands mid-write.
    foreach (var candidate in new[] { file.FullName, Path.ChangeExtension(file.FullName, ".bak") })
    {
        if (!File.Exists(candidate)) continue;
        try
        {
            var data = SaveReader.Parse(SaveReader.Decompress(candidate));
            data["file"] = Path.GetFileName(candidate);
            data["fileModified"] = File.GetLastWriteTimeUtc(candidate).ToString("o");
            data["saves"] = saves.Select(f => new { name = f.Name, modified = f.LastWriteTimeUtc.ToString("o") });
            return data;
        }
        catch (Exception) { /* try the backup */ }
    }
    return new { error = $"Could not read {file.Name} or its backup." };
}

// Parsing the save is the only expensive work, so do it one request at a time and reuse the
// result for a few seconds. A burst of requests then costs at most one parse per file per window.
var saveLock = new SemaphoreSlim(1, 1);
var saveCache = new Dictionary<string, (DateTime at, byte[] body)>();
var cacheFor = TimeSpan.FromSeconds(5);

async Task<byte[]> GetSaveJson(string? wanted)
{
    string key = wanted ?? "";
    await saveLock.WaitAsync();
    try
    {
        if (saveCache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.at < cacheFor) return hit.body;
        var body = JsonSerializer.SerializeToUtf8Bytes(LoadSave(wanted), json);
        if (saveCache.Count > 32) saveCache.Clear(); // keys come from the query string: keep the cache bounded
        saveCache[key] = (DateTime.UtcNow, body);
        return body;
    }
    finally { saveLock.Release(); }
}

// Game data (recipes, intervals, XP) comes from the installed game, read once and kept.
string? gameArg = null;
for (int i = 0; i < args.Length - 1; i++) if (args[i] == "--game") gameArg = args[i + 1];
var gameDataTask = Task.Run(() =>
{
    try
    {
        var exe = GameData.FindExe(gameArg);
        if (exe == null) return JsonSerializer.SerializeToUtf8Bytes(new { error = "Could not find Melvor2.exe in your Steam libraries. Start with --game \"<path to Melvor2.exe>\"." }, json);
        var data = GameData.Load(exe);
        Console.WriteLine($"Read game data from {exe}");
        return JsonSerializer.SerializeToUtf8Bytes(data, json);
    }
    catch (Exception e)
    {
        Console.WriteLine($"Could not read the game data: {e.Message}");
        return JsonSerializer.SerializeToUtf8Bytes(new { error = "Could not read the game data: " + e.Message }, json);
    }
});

var listener = new HttpListener();
string url = $"http://localhost:{port}/";
listener.Prefixes.Add(url);
try { listener.Start(); }
catch (HttpListenerException e)
{
    Console.WriteLine($"Could not listen on {url}: {e.Message}. Is the calculator already running? Try --port 5179.");
    return;
}

Console.WriteLine($"Melvor Idle 2 calculator running at {url}");
Console.WriteLine($"Reading saves from {(fixedFile ?? saveRoot)}");
Console.WriteLine("Leave this window open while you use it; close it to stop.");
if (!noBrowser) try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }

while (true)
{
    var ctx = await listener.GetContextAsync();
    _ = Task.Run(async () =>
    {
        try
        {
            var path = ctx.Request.Url!.AbsolutePath;
            byte[] body; string type;
            if (ctx.Request.HttpMethod != "GET" && ctx.Request.HttpMethod != "HEAD")
            {
                ctx.Response.StatusCode = 405; body = []; type = "text/plain";
            }
            else if (path == "/api/gamedata")
            {
                body = await gameDataTask;
                type = "application/json";
            }
            else if (path == "/api/save")
            {
                body = await GetSaveJson(ctx.Request.QueryString["file"]);
                type = "application/json";
            }
            else if (path == "/" || path == "/index.html") { body = Encoding.UTF8.GetBytes(html); type = "text/html; charset=utf-8"; }
            else { ctx.Response.StatusCode = 404; body = []; type = "text/plain"; }
            ctx.Response.ContentType = type;
            var h = ctx.Response.Headers;
            h["Cache-Control"] = "no-store";
            h["X-Content-Type-Options"] = "nosniff";
            h["X-Frame-Options"] = "DENY";
            h["Referrer-Policy"] = "no-referrer";
            h["Content-Security-Policy"] = "default-src 'none'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; " +
                "connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            ctx.Response.OutputStream.Write(body);
        }
        catch (Exception e) { Console.WriteLine(e.Message); }
        finally { ctx.Response.Close(); }
    });
}
