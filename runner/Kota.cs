using System.Collections.Concurrent;
using System.Text.Json;

/// Bir sağlayıcının kullanım penceresi. Dakika: pencerenin uzunluğu (300 = 5 saatlik oturum).
public record Pencere(string Kim, double Yuzde, double Dakika, DateTimeOffset Sifirlanir)
{
    public bool Oturum => Dakika <= 24 * 60;
    public string Ad => Kim + (Oturum ? " oturumu" : Dakika <= 7 * 24 * 60 ? " haftalık hakkı" : " aylık hakkı");
}

/// Claude ve ChatGPT'nin gerçek kullanım yüzdeleri; yalnızca sağlayıcının bildirdiği değerler, tahmin yok.
public class Kota(EkipConfig cfg)
{
    readonly ConcurrentDictionary<string, Pencere> _pencere = [];
    DateTime _claude, _chatgpt;

    public event Action? Degisti;

    public Pencere[] Oku(string kim) => [.. _pencere.Values.Where(p => p.Kim == kim).Select(p => p.Sifirlanir <= DateTimeOffset.UtcNow ? p with { Yuzde = 0 } : p)];

    /// Claude'un her yanıtla gönderdiği rate_limit_event.
    public void ClaudeOlayi(JsonElement e)
    {
        if (!e.TryGetProperty("rate_limit_info", out var i) || !i.TryGetProperty("unifiedWindows", out var w) || w.ValueKind != JsonValueKind.Object) return;
        foreach (var (ad, dakika) in new[] { ("five_hour", 300d), ("seven_day", 10080d) })
            if (w.TryGetProperty(ad, out var x) && x.TryGetProperty("utilization", out var u) && u.ValueKind == JsonValueKind.Number)
            {
                var son = x.TryGetProperty("resetsAt", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt64() : DateTimeOffset.UtcNow.AddMinutes(dakika).ToUnixTimeSeconds();
                _pencere["claude/" + ad] = new("Claude", u.GetDouble() * 100, dakika, DateTimeOffset.FromUnixTimeSeconds(son));
                if (ad == "five_hour") _claude = DateTime.UtcNow;
            }
        Degisti?.Invoke();
    }

    /// Son bildirim eskiyse en ucuz modele tek kelimelik istekle yeniden okur. Okunamazsa false.
    public async Task<bool> ClaudeOku(double azamiDakika, CancellationToken ct)
    {
        if (DateTime.UtcNow - _claude < TimeSpan.FromMinutes(azamiDakika)) return true;
        var once = DateTime.UtcNow;
        await Dene(async t => await Proc.Run(cfg.ClaudeKomutu, ["-p", "--output-format", "stream-json", "--verbose", "--model", "haiku", "--tools", "", "--no-session-persistence"],
            cfg.Temp, "Yalnızca tamam yaz.", line => { if (Json(line) is { } e && Tur(e) == "rate_limit_event") ClaudeOlayi(e); }, t), ct);
        return _claude >= once;
    }

    /// GPT ve Codex aynı ChatGPT hakkını kullanır. Bu okuma hak harcamaz.
    public async Task<bool> ChatGptOku(bool zorla, CancellationToken ct)
    {
        if (!zorla && DateTime.UtcNow - _chatgpt < TimeSpan.FromMinutes(2)) return true;
        var once = DateTime.UtcNow;
        await Dene(async t =>
        {
            var bitti = new TaskCompletionSource();
            using var kes = t.Register(() => bitti.TrySetResult());
            await Proc.Run(cfg.CodexKomutu, ["app-server"], cfg.Temp,
                "{\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"ai-ekip\",\"title\":\"AI Ekip\",\"version\":\"1.0\"}}}\n{\"method\":\"initialized\"}\n{\"id\":2,\"method\":\"account/rateLimits/read\"}\n",
                line =>
                {
                    if (Json(line) is not { } e || !e.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || id.GetInt32() != 2) return;
                    if (e.TryGetProperty("result", out var r) && r.TryGetProperty("rateLimits", out var l)) ChatGptYaniti(l);
                    bitti.TrySetResult();
                }, t, acikTut: bitti.Task);
        }, ct);
        return _chatgpt >= once;
    }

    void ChatGptYaniti(JsonElement l)
    {
        foreach (var ad in new[] { "primary", "secondary" })
            if (l.TryGetProperty(ad, out var x) && x.ValueKind == JsonValueKind.Object && x.TryGetProperty("usedPercent", out var u) && u.ValueKind == JsonValueKind.Number)
            {
                double Sayi(string n, double d) => x.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : d;
                var dakika = Sayi("windowDurationMins", 300);
                _pencere["chatgpt/" + ad] = new("ChatGPT", u.GetDouble(), dakika, DateTimeOffset.FromUnixTimeSeconds((long)Sayi("resetsAt", DateTimeOffset.UtcNow.AddMinutes(dakika).ToUnixTimeSeconds())));
                _chatgpt = DateTime.UtcNow;
            }
            else _pencere.TryRemove("chatgpt/" + ad, out _);
        Degisti?.Invoke();
    }

    static async Task Dene(Func<CancellationToken, Task> is_, CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(60));
        try { await is_(t.Token); }
        catch (Exception e) when (!ct.IsCancellationRequested) { Console.WriteLine("Kullanım okunamadı: " + e.Message); }
    }
    static JsonElement? Json(string s) { try { var e = JsonDocument.Parse(s).RootElement; return e.ValueKind == JsonValueKind.Object ? e : null; } catch (JsonException) { return null; } }
    static string? Tur(JsonElement e) => e.TryGetProperty("type", out var t) ? t.GetString() : null;
}
