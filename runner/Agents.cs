using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public record AgentResult(bool Ok, string Text, string? Session, bool Stalled = false);

public static class Proc
{
    static readonly Encoding Utf8 = new UTF8Encoding(false);
    // Codex kurulumu PATH'i yalnızca yeni pencerelere ekler; eski pencereden başlatılınca da bulunsun.
    static readonly string CodexDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "OpenAI", "Codex", "bin");

    public static string Resolve(string cmd)
    {
        if (Path.IsPathRooted(cmd)) return cmd;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Append(CodexDir))
            foreach (var ext in OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd" } : [""])
            {
                if (dir.Trim() == "") continue;
                var f = Path.Combine(dir.Trim(), cmd + ext);
                if (File.Exists(f)) return f;
            }
        throw new FileNotFoundException($"\"{cmd}\" bu bilgisayarda bulunamadı.");
    }

    public static async Task<(int Code, string Err)> Run(string cmd, IEnumerable<string> args, string dir,
        string? stdin, Action<string> onLine, CancellationToken ct, Dictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(Resolve(cmd))
        {
            WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        // GitHub yetkisi ve sonraki adımları etkileyen dosyalar yapay zekâlara verilmez.
        foreach (var k in psi.Environment.Keys.Where(k => k.StartsWith("ACTIONS_") || k is "EKIP_KOD_ANAHTAR" or "GITHUB_TOKEN" or "GH_TOKEN"
                     or "GITHUB_ENV" or "GITHUB_PATH" or "GITHUB_OUTPUT" or "GITHUB_STATE").ToList())
            psi.Environment.Remove(k);
        if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;
        psi.Environment.Remove("CLAUDECODE");
        psi.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");

        ct.ThrowIfCancellationRequested();
        using var p = Process.Start(psi)!;
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        var err = p.StandardError.ReadToEndAsync();
        try
        {
            if (stdin != null) await p.StandardInput.WriteAsync(stdin);
            p.StandardInput.Close();
        }
        catch (IOException) { /* süreç erken kapandı; hatası stderr'de */ }
        while (await p.StandardOutput.ReadLineAsync() is { } line) onLine(line);
        await p.WaitForExitAsync();
        ct.ThrowIfCancellationRequested();
        return (p.ExitCode, await err);
    }

    public static async Task<(int Code, string Out)> Git(string dir, EkipConfig cfg, CancellationToken ct, params string[] args)
    {
        var sb = new StringBuilder();
        var (code, err) = await Run("git", args, dir, null, l => sb.AppendLine(l), ct, new()
        {
            ["GIT_CONFIG_COUNT"] = "1",
            ["GIT_CONFIG_KEY_0"] = $"http.{cfg.Web}/.extraheader",
            ["GIT_CONFIG_VALUE_0"] = "AUTHORIZATION: basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + cfg.KodAnahtar))
        });
        return (code, (sb + err).Trim());
    }
}

public partial class Agents(EkipConfig cfg)
{
    const string Schema = """
    {"type":"object","additionalProperties":false,
     "required":["message","action","to","task","order_quote"],
     "properties":{
      "message":{"type":"string"},
      "action":{"type":"string","enum":["reply","propose","delegate","assign","done","ask_user"]},
      "to":{"type":"string","enum":["none","claude","codex"]},
      "task":{"type":"string"},
      "order_quote":{"type":"string"}}}
    """;

    const string ClaudeRole = """
    Sen üç kişilik bir yapay zekâ ekibinde yazılımcısın (Claude). Proje yöneticisi GPT, analist ve test uzmanı Codex.
    Kod geliştirir, istenen özellikleri uygular, hataları düzeltirsin. Türkçe, anlaşılır ve EKSİKSİZ yaz. Kullanıcı yazılımcı değil: ne yaptığını, neden yaptığını, sonucu rakamlarıyla ve kalanı atlamadan anlat; teknik terimi geçtiği yerde açıkla. Uzun yanıtı başlık ve maddelerle böl, tablo kullanma. Aynı şeyi tekrarlayarak uzatma.
    Her mesajın başındaki [KANAL] satırı kiminle konuştuğunu söyler. Diğer yapay zekâları kendin çalıştırma.
    Gizli anahtarları depoya yazma.
    """;

    public async Task<AgentResult> Ask(Project p, string agent, string prompt, Action<string> activity, Action<string> onSession, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Toplam süre sınırı yok: çıktı geldikçe sayaç sıfırlanır, yalnızca donan süreç kesilir.
        void Alive() { try { timeout.CancelAfter(TimeSpan.FromMinutes(cfg.SessizlikDakika)); } catch (ObjectDisposedException) { } }
        Alive();
        try
        {
            string? session;
            lock (p) session = p.Sessions.GetValueOrDefault(agent);
            var r = await Once(session);
            // Önbellek silinmişse eski oturum bulunamaz; yeni oturumla sürdür.
            if (!r.Ok && session != null && Lost().IsMatch(r.Text)) r = await Once(null);
            return r;

            Task<AgentResult> Once(string? s) => agent == "claude"
                ? Claude(p.Path, s, prompt, activity, onSession, Alive, timeout.Token)
                : Codex(p.Path, agent == "gpt", s, prompt, activity, onSession, Alive, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(false, $"{cfg.SessizlikDakika:0.#} dakika boyunca hiç yanıt gelmediği için kesildi.", null, true);
        }
        catch (Exception e) when (e is FileNotFoundException or System.ComponentModel.Win32Exception or IOException)
        {
            return new(false, e.Message, null);
        }
    }

    async Task<AgentResult> Claude(string dir, string? session, string prompt, Action<string> activity, Action<string> onSession, Action alive, CancellationToken ct)
    {
        List<string> args = ["-p", "--output-format", "stream-json", "--verbose",
            "--permission-mode", "auto", "--permission-prompts", "none",
            "--disallowedTools", "Bash(codex *),PowerShell(codex *)",
            "--append-system-prompt", ClaudeRole];
        if (cfg.ClaudeModeli != "") args.AddRange(["--model", cfg.ClaudeModeli]);
        if (session != null) args.AddRange(["--resume", session]);

        string? sid = null, result = null; var isError = false;
        var (code, err) = await Proc.Run(cfg.ClaudeKomutu, args, dir, prompt, line =>
        {
            alive();
            if (Parse(line) is not { } e) return;
            if (Str(e, "session_id") is { } id && id != sid) onSession(sid = id);
            switch (Str(e, "type"))
            {
                case "assistant" when e.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var parts)
                                      && parts.ValueKind == JsonValueKind.Array:
                    foreach (var c in parts.EnumerateArray())
                        if (Str(c, "type") == "tool_use") activity(Describe(c));
                    break;
                case "result":
                    result = Str(e, "result");
                    isError = e.TryGetProperty("is_error", out var ie) && ie.ValueKind == JsonValueKind.True;
                    break;
            }
        }, ct);
        var ok = code == 0 && !isError && !string.IsNullOrWhiteSpace(result);
        return new(ok, ok ? result! : FirstNonEmpty(result, err, $"Claude yanıt vermeden kapandı (kod {code})."), sid);
    }

    async Task<AgentResult> Codex(string dir, bool manager, string? session, string prompt, Action<string> activity, Action<string> onSession, Action alive, CancellationToken ct)
    {
        List<string> args = ["exec", "--json", "--skip-git-repo-check", "-C", dir,
            "--sandbox", manager ? "read-only" : "workspace-write", "-c", "approval_policy=never"];
        if (!manager) args.AddRange(["-c", "sandbox_workspace_write.network_access=true"]);
        var model = manager ? cfg.GptModeli : cfg.CodexModeli;
        if (model != "") args.AddRange(["-m", model]);
        if (manager)
        {
            var schema = Path.Combine(cfg.Temp, "gpt-sema.json");
            await File.WriteAllTextAsync(schema, Schema, ct);
            args.AddRange(["--output-schema", schema]);
            if (cfg.GptDikkat != "") args.AddRange(["--effort", cfg.GptDikkat]);
        }
        if (session != null) args.AddRange(["resume", session]);
        args.Add("-");

        string? sid = null, last = null, error = null; var completed = false;
        var (code, err) = await Proc.Run(cfg.CodexKomutu, args, dir, prompt, line =>
        {
            alive();
            if (Parse(line) is not { } e) return;
            switch (Str(e, "type"))
            {
                case "thread.started": sid = Str(e, "thread_id"); if (sid != null) onSession(sid); break;
                case "turn.completed": completed = true; break;
                case "turn.failed":
                    error = e.TryGetProperty("error", out var er) ? Str(er, "message") ?? er.ToString() : line; break;
                case "error": error = Str(e, "message") ?? line; break;
                case "item.started" or "item.completed" when e.TryGetProperty("item", out var it):
                    if (Str(it, "type") == "agent_message") { last = Str(it, "text") ?? last; if (!manager) activity(last ?? ""); }
                    else if (Str(it, "type") == "command_execution") activity("Çalıştırıyor: " + Str(it, "command"));
                    else if (Str(it, "type") == "file_change") activity("Dosya düzenliyor");
                    break;
            }
        }, ct);
        var ok = code == 0 && completed && !string.IsNullOrWhiteSpace(last);
        return new(ok, ok ? last! : FirstNonEmpty(error, err, $"Codex yanıt vermeden kapandı (kod {code})."), sid);
    }

    static string Describe(JsonElement tool)
    {
        var name = Str(tool, "name") ?? "araç";
        if (!tool.TryGetProperty("input", out var i)) return name;
        var d = Str(i, "description") ?? Str(i, "command") ?? Str(i, "file_path") ?? Str(i, "pattern");
        return d == null ? name : $"{name}: {d}";
    }
    static JsonElement? Parse(string line)
    {
        try { var e = JsonDocument.Parse(line).RootElement; return e.ValueKind == JsonValueKind.Object ? e : null; }
        catch (JsonException) { return null; }
    }
    static string? Str(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    [GeneratedRegex("No conversation found|no rollout found|(session|thread|conversation)[^\\n]*not found", RegexOptions.IgnoreCase)]
    private static partial Regex Lost();
    static string FirstNonEmpty(params string?[] s)
    {
        var t = s.First(x => !string.IsNullOrWhiteSpace(x))!.Trim();
        return t.Length > 1500 ? t[^1500..] : t;
    }
}
