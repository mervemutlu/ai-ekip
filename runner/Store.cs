using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public class EkipConfig
{
    static string Env(string n, string d) => Environment.GetEnvironmentVariable(n) is { Length: > 0 } v ? v : d;
    public string Repo = Env("GITHUB_REPOSITORY", "");
    public string Api = Env("GITHUB_API_URL", "https://api.github.com");
    public string Web = Env("GITHUB_SERVER_URL", "https://github.com");
    public string Token = Env("GITHUB_TOKEN", "");
    public string Workspace = Env("EKIP_PROJE", Env("GITHUB_WORKSPACE", ""));
    public string Temp = Env("RUNNER_TEMP", Path.GetTempPath());
    public string DefaultBranch = Env("EKIP_ANA_DAL", "main");
    // Sohbetler tek özel depoda (Repo) durur; kod başka bir depodan gelebilir.
    public string Kod = Env("EKIP_KOD", Env("GITHUB_REPOSITORY", ""));
    public string KodAnahtar = Env("EKIP_KOD_ANAHTAR", Env("GITHUB_TOKEN", ""));
    public string MerkezDal = Env("EKIP_MERKEZ_DAL", Env("EKIP_ANA_DAL", "main"));
    public string Etiket = Env("EKIP_ETIKET", "ai-ekip"); // "ai-ekip" ya da "proje:ad"
    public string ClaudeKomutu = Env("EKIP_CLAUDE", "claude");
    public string CodexKomutu = Env("EKIP_CODEX", "codex");
    public string GptModeli = Env("EKIP_GPT_MODELI", "gpt-6-luna");
    public string GptDikkat = Env("EKIP_GPT_DIKKAT", "high"); // düşünme düzeyi: low, medium, high
    public string ClaudeModeli = Env("EKIP_CLAUDE_MODELI", "");
    public string CodexModeli = Env("EKIP_CODEX_MODELI", "");
    public double KotaDur = double.Parse(Env("EKIP_KOTA_DUR", "80"));       // biri buna gelince hepsi durur
    public double KotaDevam = double.Parse(Env("EKIP_KOTA_DEVAM", "50"));   // hepsi bunun altına inince sürer
    public double KotaHafta = double.Parse(Env("EKIP_KOTA_HAFTA", "95"));   // Claude'un haftalık hakkı hiç aşılmasın
    public double KotaDakika = double.Parse(Env("EKIP_KOTA_DAKIKA", "60"));
    public int AzamiAdim = int.Parse(Env("EKIP_AZAMI_ADIM", "30"));
    public double SessizlikDakika = double.Parse(Env("EKIP_SESSIZLIK_DAKIKA", "60"));
    public double BostaDakika = double.Parse(Env("EKIP_BOSTA_DAKIKA", "4"));
    public double AzamiDakika = double.Parse(Env("EKIP_AZAMI_DAKIKA", "315"));
}

public class Message
{
    public string Channel = "", From = "", To = "", Text = "", Kind = "chat", Task = "";
}

public class TeamRun
{
    public string Goal { get; set; } = "";
    public string State { get; set; } = "running"; // running | waiting | stopped | done
    public int Steps { get; set; }
    // Uzun olabilen metinler durumdan ayrı, sıkıştırılmış saklanır (bkz. Store.SaveLong).
    internal string NextPrompt { get; set; } = "";
    public bool Unreviewed { get; set; }  // Claude'un Codex'in henüz bakmadığı işi var
    internal Dictionary<string, string> Reports { get; set; } = []; // ekip arkadaşına henüz iletilmemiş son raporlar
    public List<string> Notes { get; set; } = [];
}

/// "AI Ekip · Ekip" konusunun gövdesinde saklanır; makine kapanınca kaybolmaz.
public class Project
{
    public Dictionary<string, string> Sessions { get; set; } = [];
    public TeamRun? Run { get; set; }
    internal List<string> Jobs = []; // kullanıcının ekibe verdiği işler, kendi sözleriyle (son 5)
    /// İşler uzun olabilir; konu gövdesinin 65 bin karakter sınırına sığsın diye sıkıştırılır.
    public string JobsZip
    {
        get => Store.Zip(JsonSerializer.Serialize(Jobs));
        set { Jobs = JsonSerializer.Deserialize<List<string>>(Store.Unzip(value))!; Seeded = true; }
    }
    internal bool Seeded; // işler yeni biçimde okundu, eski yazışmalardan aramaya gerek yok

    /// Kullanıcının sözlerini kalıcı saklar; aynı işin yeniden gönderilen hâli eskisinin yerine geçer.
    public void AddJob(string words)
    {
        static string Key(string t) => t.Length > 200 ? t[..200] : t;
        Jobs.RemoveAll(j => Key(j) == Key(words));
        Jobs.Add(words);
        // Yer açılırken asıl iş değil, en kısa eski mesaj ("Birleştirdim" gibi) düşer.
        while (Jobs.Count > 5) Jobs.Remove(Jobs.SkipLast(1).Where(j => j != MainJob).MinBy(j => j.Length)!);
    }

    public const int LongJob = 300; // bundan uzun kullanıcı mesajı iş tanımı sayılır
    public const string Extra = "EK İŞ:"; // asıl işin yerine geçmeyen ek istek
    internal string MainJob => Jobs.LastOrDefault(j => j.Length > LongJob && !j.StartsWith(Extra)) ?? Jobs.LastOrDefault() ?? "";
    public DateTimeOffset? KotaBekle { get; set; } // doluysa ekip kullanım sınırı için durdu; yeniden bakılacak zaman
    public string ChatGpt { get; set; } = "";      // "": kullanılıyor, "dolu"/"okunamadı": GPT ve Codex'in işini Claude yapıyor
    public string Branch { get; set; } = "";
    public string ActiveAgent { get; set; } = "";
    public string Activity { get; set; } = "";
    public DateTimeOffset Alive { get; set; }

    internal string Path = "";
    internal readonly SemaphoreSlim Gate = new(1, 1);    // dosya değiştirebilenler: Claude, Codex, git
    internal readonly SemaphoreSlim GptGate = new(1, 1); // GPT salt okur; Claude çalışırken de yanıt verebilir
    internal CancellationTokenSource Cts = new();
    internal int Busy;
}

public record Incoming(long Id, string Channel, string Text, bool Stop, long Decide, bool Approve);

/// Yazışmaların ve durumun GitHub Issues üzerindeki hâli.
public partial class Store
{
    public static readonly string[] Channels = ["ekip", "gpt", "claude", "codex"];
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }; // Türkçe harfler konu gövdesi sınırını doldurmasın

    readonly EkipConfig _cfg;
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    readonly string _owner;
    readonly Dictionary<string, int> _issues = [];
    readonly HashSet<long> _seen = [];
    readonly System.Threading.Channels.Channel<Func<Task>> _outbox = System.Threading.Channels.Channel.CreateUnbounded<Func<Task>>();
    readonly Task _pump;
    readonly DateTimeOffset _since = DateTimeOffset.UtcNow.AddDays(-2);
    string? _etag;
    int _stateQueued;
    readonly Dictionary<string, string> _long = [];

    public Project Project { get; private set; } = new();

    public Store(EkipConfig cfg)
    {
        _cfg = cfg;
        _owner = cfg.Repo.Split('/')[0];
        _http.BaseAddress = new Uri($"{cfg.Api.TrimEnd('/')}/repos/{cfg.Repo}/");
        _http.DefaultRequestHeaders.Authorization = new("Bearer", cfg.Token);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ai-ekip");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        _pump = Task.Run(async () =>
        {
            await foreach (var job in _outbox.Reader.ReadAllAsync())
                for (var i = 1; ; i++)
                    try { await job(); break; }
                    catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
                    {
                        Console.WriteLine($"GitHub yazma hatası ({i}): {e.Message}");
                        if (i == 5) break;
                        await Task.Delay(TimeSpan.FromSeconds(3 * i));
                    }
        });
    }

    public async Task Load()
    {
        Dictionary<string, string> texts = [];
        foreach (var i in await _http.GetFromJsonAsync<JsonElement[]>($"issues?labels={Uri.EscapeDataString(_cfg.Etiket)}&state=all&per_page=100") ?? [])
        {
            var ch = Array.Find(Channels, c => (i.GetProperty("title").GetString() + " · ").StartsWith(Title(c) + " · "));
            if (ch == null || _issues.ContainsKey(ch)) continue;
            _issues[ch] = i.GetProperty("number").GetInt32();
            if (ch == "ekip" && StateMark().Match(i.GetProperty("body").GetString() ?? "") is { Success: true } m)
                Project = JsonSerializer.Deserialize<Project>(m.Groups[1].Value, Json)!;
            if (LongMark().Match(i.GetProperty("body").GetString() ?? "") is { Success: true } l)
                texts[ch] = _long[ch] = Unzip(l.Groups[1].Value);
        }
        if (_issues.Count < Channels.Length) throw new Exception("AI Ekip konuları eksik. kurulum/kur.ps1 dosyasını yeniden çalıştırın.");
        if (!Project.Seeded && Project.Run != null) await SeedJobs(); // hedefi yeniler, aşağıdaki istem ondan sonra kurulmalı
        if (Project.Run is { State: "running" or "waiting" } run)
        {
            run.NextPrompt = texts.GetValueOrDefault("gpt") is { Length: > 0 } next ? next
                : "Sistem: Makine değişti. İşin durumunu klasörden ve önceki konuşmadan değerlendir, sıradaki adımı seç.\nİş:\n" + run.Goal;
            foreach (var w in new[] { "claude", "codex" })
                if (texts.GetValueOrDefault(w) is { Length: > 0 } rep) run.Reports[w] = rep;
        }
        Project.Path = _cfg.Workspace;
        Project.ActiveAgent = Project.Activity = "";
    }

    /// Eski sürüm işi eksik saklıyordu: Ekip ve GPT sekmelerindeki uzun kullanıcı mesajları iş tanımıdır.
    async Task SeedJobs()
    {
        List<(long Id, string Text)> found = [];
        foreach (var ch in new[] { "ekip", "gpt" })
            for (var page = 1; page <= 10; page++)
            {
                var items = await _http.GetFromJsonAsync<JsonElement[]>($"issues/{_issues[ch]}/comments?per_page=100&page={page}") ?? [];
                foreach (var c in items)
                {
                    var text = Mark().Replace(c.GetProperty("body").GetString() ?? "", "").Trim();
                    if (c.GetProperty("user").GetProperty("login").GetString() == _owner && text.Length > global::Project.LongJob)
                        found.Add((c.GetProperty("id").GetInt64(), text));
                }
                if (items.Length < 100) break;
            }
        foreach (var (_, text) in found.OrderBy(f => f.Id)) Project.AddJob(text);
        if (found.Count > 0) { Project.Run!.Goal = Engine.GoalFor(Project.MainJob, Project.Run.Goal); Project.Run.Notes.Add(Engine.NewJobNote); }
    }

    static string Title(string ch) => "AI Ekip · " + ch switch { "ekip" => "Ekip", "gpt" => "GPT", "claude" => "Claude", _ => "Codex" };

    /// Sahibinin henüz işlenmemiş (👀 konmamış) yorumları, eskiden yeniye.
    public async Task<List<Incoming>> Poll()
    {
        List<Incoming> found = [];
        for (var page = 1; ; page++)
        {
            var req = new HttpRequestMessage(HttpMethod.Get,
                $"issues/comments?since={_since:yyyy-MM-ddTHH:mm:ssZ}&sort=created&direction=desc&per_page=100&page={page}");
            if (page == 1 && _etag != null) req.Headers.TryAddWithoutValidation("If-None-Match", _etag);
            using var res = await _http.SendAsync(req);
            if (res.StatusCode == HttpStatusCode.NotModified) return found;
            res.EnsureSuccessStatusCode();
            if (page == 1) _etag = res.Headers.ETag?.ToString();
            var items = (await res.Content.ReadFromJsonAsync<JsonElement[]>())!;
            foreach (var c in items)
            {
                var id = c.GetProperty("id").GetInt64();
                if (c.GetProperty("user").GetProperty("login").GetString() != _owner) continue;
                if (c.GetProperty("reactions").GetProperty("eyes").GetInt32() > 0 || _seen.Contains(id)) continue;
                var number = int.Parse(c.GetProperty("issue_url").GetString()!.Split('/')[^1]);
                var ch = _issues.FirstOrDefault(x => x.Value == number).Key;
                if (ch == null) continue;
                _seen.Add(id);
                var body = c.GetProperty("body").GetString() ?? "";
                var mark = Mark().Match(body);
                var meta = mark.Success ? JsonDocument.Parse(mark.Groups[1].Value).RootElement : default;
                bool Flag(string n) => mark.Success && meta.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
                var decide = mark.Success && meta.TryGetProperty("decide", out var d) ? d.GetInt64() : 0;
                found.Add(new(id, ch, Mark().Replace(body, "").Trim(), Flag("stop"), decide, Flag("approve")));
            }
            if (items.Length < 100) break;
        }
        found.Reverse();
        return found;
    }

    /// Bir sekmenin son yazışmaları, eskiden yeniye. Yapay zekânın kendi hafızası kaybolsa da konuşma buradan bilinir.
    public async Task<string> Recent(string channel, int count, long before = long.MaxValue)
    {
        List<string> lines = [];
        try
        {
            var total = (await _http.GetFromJsonAsync<JsonElement>($"issues/{_issues[channel]}")).GetProperty("comments").GetInt32();
            // +1: sayım ile okuma arasında yeni sayfa açılmış olabilir.
            for (var page = total / 100 + 1; page >= 1 && lines.Count < count; page--)
            {
                var items = await _http.GetFromJsonAsync<JsonElement[]>($"issues/{_issues[channel]}/comments?per_page=100&page={page}") ?? [];
                foreach (var c in items.Reverse())
                {
                    if (lines.Count >= count) break;
                    if (c.GetProperty("id").GetInt64() >= before) continue;
                    var user = c.GetProperty("user").GetProperty("login").GetString() == _owner;
                    var text = Mark().Replace(c.GetProperty("body").GetString() ?? "", "").Replace("\u200b", "").Trim();
                    if (!user && text.StartsWith("Ekip işe başladı: ")) continue; // GPT'nin eski özeti; asıl iş ayrıca veriliyor
                    var max = user ? 4000 : 1500;
                    if (text.Length > max) text = text[..max] + " …";
                    lines.Add((user ? "Kullanıcı: " : "") + text);
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { Console.WriteLine("Geçmiş okunamadı: " + e.Message); }
        lines.Reverse();
        return string.Join("\n---\n", lines);
    }

    public async Task Seen(long id) =>
        (await _http.PostAsJsonAsync($"issues/comments/{id}/reactions", new { content = "eyes" })).EnsureSuccessStatusCode();

    /// Onaylanan önerinin işi; yalnızca Actions'ın yazdığı öneri yorumundan okunur.
    public async Task<string?> PlanTask(long commentId)
    {
        using var res = await _http.GetAsync($"issues/comments/{commentId}");
        if (!res.IsSuccessStatusCode) return null;
        var c = await res.Content.ReadFromJsonAsync<JsonElement>();
        var m = Mark().Match(c.GetProperty("body").GetString() ?? "");
        if (!m.Success || c.GetProperty("user").GetProperty("login").GetString() != "github-actions[bot]") return null;
        var e = JsonDocument.Parse(m.Groups[1].Value).RootElement;
        return e.GetProperty("kind").GetString() == "plan" ? e.GetProperty("task").GetString() : null;
    }

    public void Add(Message m)
    {
        // GitHub yorum başına 65 bin karakter alır; uzun mesaj kesilmez, parçalara bölünür.
        if (m.Text.Length > 50_000)
        {
            var cut = m.Text.LastIndexOf('\n', 49_999, 10_000);
            if (cut < 0) cut = char.IsHighSurrogate(m.Text[49_999]) ? 49_999 : 50_000;
            Add(new Message { Channel = m.Channel, From = m.From, To = m.To, Kind = m.Kind == "plan" ? "chat" : m.Kind, Text = m.Text[..cut] });
            Add(new Message { Channel = m.Channel, From = m.From, To = m.To, Kind = m.Kind, Task = m.Task, Text = m.Text[cut..] });
            return;
        }
        var text = m.Text;
        // "@claude" gibi adlar GitHub'da gerçek kullanıcılara bildirim göndermesin.
        text = text.Replace("@", "@\u200b");
        var meta = JsonSerializer.Serialize(new { m.From, m.To, m.Kind, task = m.Task }, Json).Replace("--", "\\u002d\\u002d");
        var head = m.Kind == "system" ? "" : $"**{Engine.Label(m.From)}{(m.To is "" or "user" ? "" : " → " + Engine.Label(m.To))}**\n\n";
        var body = $"<!-- ai-ekip {meta} -->\n{head}{text}" + (m.Kind == "plan" ? "\n\n> " + m.Task.Replace("@", "@\u200b").Replace("\n", "\n> ") : "");
        _outbox.Writer.TryWrite(async () =>
            (await _http.PostAsJsonAsync($"issues/{_issues[m.Channel]}/comments", new { body })).EnsureSuccessStatusCode());
    }

    /// Durumu yazar; art arda gelen değişiklikler tek yazmada birleşir.
    public void Changed()
    {
        if (Interlocked.Exchange(ref _stateQueued, 1) == 1) return;
        _outbox.Writer.TryWrite(async () =>
        {
            Interlocked.Exchange(ref _stateQueued, 0);
            string json;
            lock (Project) { Project.Alive = DateTimeOffset.UtcNow; json = JsonSerializer.Serialize(Project, Json).Replace("--", "\\u002d\\u002d"); }
            var body = $"AI Ekip bu konuyu yazışma ve durum için kullanıyor; gövdesini değiştirmeyin.\n\n<!-- ai-ekip-durum {json} -->";
            (await _http.PatchAsJsonAsync($"issues/{_issues["ekip"]}", new { body })).EnsureSuccessStatusCode();
            await SaveLong();
        });
    }

    /// Raporları ve sıradaki istemi, değiştiklerinde GPT/Claude/Codex konularının gövdesine sıkıştırarak yazar.
    async Task SaveLong()
    {
        Dictionary<string, string> now;
        lock (Project) now = new()
        {
            ["gpt"] = Project.Run?.NextPrompt ?? "",
            ["claude"] = Project.Run?.Reports.GetValueOrDefault("claude") ?? "",
            ["codex"] = Project.Run?.Reports.GetValueOrDefault("codex") ?? ""
        };
        foreach (var (ch, text) in now)
        {
            if (_long.GetValueOrDefault(ch, "") == text) continue;
            var zip = Zip(text);
            // Sığmazsa yalnızca makine değişiminde kaybolur; bu makinede iletim yine tam metindir.
            if (zip.Length > 64_000) { Console.WriteLine($"{ch} metni saklanamayacak kadar uzun."); zip = Zip(""); }
            var body = $"AI Ekip yazışmaları\n\n<!-- ai-ekip-metin {zip} -->";
            (await _http.PatchAsJsonAsync($"issues/{_issues[ch]}", new { body })).EnsureSuccessStatusCode();
            _long[ch] = text;
        }
    }

    internal static string Zip(string s)
    {
        using var ms = new MemoryStream();
        using (var b = new BrotliStream(ms, CompressionLevel.Optimal)) b.Write(Encoding.UTF8.GetBytes(s));
        return Convert.ToBase64String(ms.ToArray());
    }
    internal static string Unzip(string s)
    {
        using var r = new StreamReader(new BrotliStream(new MemoryStream(Convert.FromBase64String(s)), CompressionMode.Decompress), Encoding.UTF8);
        return r.ReadToEnd();
    }

    public async Task Continue() =>
        (await _http.PostAsJsonAsync("actions/workflows/ai-ekip.yml/dispatches", new { @ref = _cfg.MerkezDal, inputs = new { etiket = _cfg.Etiket } })).EnsureSuccessStatusCode();

    /// Saat başı bakan görevi açar; bekleyen kalmayınca görev kendini kapatır.
    public async Task KotaGoreviAc() =>
        (await _http.PutAsync("actions/workflows/ai-ekip-bekle.yml/enable", null)).EnsureSuccessStatusCode();

    public async Task Flush() { _outbox.Writer.Complete(); await _pump; }

    [GeneratedRegex(@"<!-- ai-ekip (\{.*?\}) -->", RegexOptions.Singleline)] private static partial Regex Mark();
    [GeneratedRegex(@"<!-- ai-ekip-metin ([A-Za-z0-9+/=]*) -->")] private static partial Regex LongMark();
    [GeneratedRegex(@"<!-- ai-ekip-durum (\{.*\}) -->", RegexOptions.Singleline)] private static partial Regex StateMark();
}
