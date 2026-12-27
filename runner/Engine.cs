using System.Text.Json;
using System.Text.RegularExpressions;

/// Kimin ne zaman çalışacağına karar veren tek yer.
/// Doğrudan sohbette yalnızca yazılan yapay zekâ çalışır; ekip işi ancak StartRun ile başlar.
public partial class Engine(Store store, Agents agents, EkipConfig cfg)
{
    readonly Project p = store.Project;

    public static readonly string[] Names = ["gpt", "claude", "codex"];

    record Decision(string Message, string Action, string To, string Task, string Order_quote);

    const string GptRole = """
    Sen üç kişilik bir yapay zekâ ekibinin proje yöneticisisin (GPT). Ekibin: Claude (yazılımcı), Codex (analist ve test uzmanı).
    Kullanıcının isteğini teknik görevlere dönüştürür, görev dağıtır, kodu inceler, eksikleri takip edersin. Dosya değiştirmezsin.
    Türkçe, kısa ve net yaz; mesajların telefondan okunuyor. Yanıtın verilen JSON şemasındadır; kullanılmayan alanlar "" ya da "none" olur.
    """;

    const string GptDirect = """
    [KANAL: kullanıcıyla özel sohbet]
    action seçenekleri:
    - reply: normal yanıt. Soru, fikir ve sohbet için hep bunu kullan.
    - propose: iş Claude/Codex'e yaptırılmaya uygunsa ama kullanıcı bunu açıkça istemediyse. message içinde "ekibe yaptırayım mı?" diye sor, task alanına yapılacak işi yaz.
    - delegate: YALNIZCA kullanıcı bu son mesajında işi ekibe/Claude'a/Codex'e yaptırmanı açıkça söylediyse ya da önerini onayladıysa. task alanına işi, order_quote alanına bunu söylediği kelimeleri mesajından birebir yaz.
    Emin değilsen propose kullan.
    Kullanıcının mesajı:
    """;

    const string GptTeam = """
    [KANAL: ekip çalışması] Kullanıcı başında değil; işi ekipçe bitirin.
    action seçenekleri:
    - assign: to alanına claude ya da codex, task alanına kabul ölçütleriyle birlikte net görev yaz. Tek seferde tek görev.
    - done: iş bitti, Codex inceledi ve testler geçti. message alanına kullanıcı için kısa sonuç özeti yaz; doğrulanmamış şeyi doğrulanmış gibi yazma.
    - ask_user: yalnızca kullanıcısız ilerlemek imkânsızsa (gizli anahtar, ödeme, geri alınamaz karar). Diğer kararları kendin ver.
    Çalışma klasörünün sana salt okunur olması normaldir ve engel değildir: dosya değiştirmeyi Claude, komut ve test çalıştırmayı Codex yapabilir. Bunlar için kullanıcıya sorma, assign kullan.
    Kodlama Claude'un, inceleme/test/güvenlik Codex'in işi. Commit ve push'u sistem yapıyor, görev olarak verme.
    """;

    const string Safety = """
    Gerçek para ya da gerçek hesapla işlem yapma: canlı borsa emri verme, para çekme; testlerde sahte veri ya da test ağı kullan. Gizli anahtar isteme, yazma, gösterme.

    """;

    const string WorkerTeam = """
    [KANAL: ekip çalışması] Görevi proje yöneticisi GPT veriyor. Kullanıcı başında değil, ona soru sorma.
    Commit, push ya da dal değişikliği yapma; sistem yapıyor. Sonunda ne yaptığını, neyi çalıştırıp doğruladığını ve kalan sorunları kısaca raporla.
    Takılırsan bir ekip arkadaşından destek isteyebilirsin: yanıtının EN SON satırı tam olarak "DESTEK @claude: soru", "DESTEK @codex: soru" ya da "DESTEK @gpt: soru" olsun.
    """;

    const string WorkerDirect = """
    [KANAL: kullanıcıyla özel sohbet] Yalnızca kullanıcıyla konuşuyorsun; diğer yapay zekâlara iş verme, destek isteme.
    Dosya değiştirirsen commit ve push'u sistem ayrı bir dala yapar; kendin yapma.
    Kullanıcının mesajı:
    """;

    const string CodexRole = """
    Sen üç kişilik bir yapay zekâ ekibinde analist ve test uzmanısın (Codex). Yönetici GPT, yazılımcı Claude.
    Kodu inceler, testleri çalıştırır, hata ve güvenlik açığı ararsın; gerekirse düzeltirsin. Türkçe, kısa ve net yaz; telefondan okunuyor.
    Yalnızca çalışma klasöründe kal, dışındaki klasörleri gezme. Commit ve push yapamazsın (.git sana kapalı); bunları sistem yapar.
    """;

    // ---------- kullanıcıdan gelenler ----------

    public void UserMessage(string channel, string text)
    {
        if (channel != "ekip") { Background(ct => Direct(channel, text, ct), channel); return; }
        lock (p)
        {
            if (p.Run is { State: "running" }) { p.Run.Notes.Add(text); store.Changed(); return; }
            if (p.Run is { State: "waiting" } r)
            {
                r.Notes.Add(text); r.State = "running"; r.Steps = 0;
                store.Changed();
                Background(ct => RunLoop(r, ct), "ekip");
                return;
            }
        }
        StartRun(text);
    }

    public void Stop()
    {
        lock (p)
        {
            p.Cts.Cancel();
            p.Cts = new();
            if (p.Run is { State: "running" or "waiting" }) p.Run.State = "stopped";
        }
        System("Durduruldu.");
        store.Changed();
    }

    /// Önceki makine iş sürerken kapandıysa kaldığı yerden sürdürür.
    public void ResumeIfInterrupted()
    {
        if (p.Run is { State: "running" } r && Volatile.Read(ref p.Busy) == 0) Background(ct => RunLoop(r, ct), "ekip");
    }

    /// Makinenin süresi dolarken çağrılır. Sürdürülecek ekip işi varsa true.
    public async Task<bool> Suspend()
    {
        var running = p.Run is { State: "running" };
        p.Cts.Cancel();
        while (Volatile.Read(ref p.Busy) > 0) await Task.Delay(200);
        await CommitAndPush("sistem", p.Run?.Goal ?? "yarım iş", "ekip", default);
        if (running) System("Makinenin süresi doldu; iş yeni makinede sürüyor.");
        return running;
    }

    /// Makine silinmeden önce gönderilmemiş iş kalmasın.
    public Task SaveLeftovers() => CommitAndPush("sistem", p.Run?.Goal ?? "yarım iş", "ekip", default);

    /// Bitmemiş çalışma dalı varsa ona geçer.
    public async Task PrepareWorkspace()
    {
        if (p.Branch == "") return;
        var remote = "origin/" + p.Branch;
        var exists = (await Git(default, "rev-parse", "--verify", "-q", remote)).Code == 0;
        var merged = exists && (await Git(default, "merge-base", "--is-ancestor", remote, "origin/" + cfg.DefaultBranch)).Code == 0;
        if (!exists || merged) { p.Branch = ""; return; }
        var (code, o) = await Git(default, "checkout", "-B", p.Branch, remote);
        if (code != 0) throw new Exception("Çalışma dalına geçilemedi: " + o);
    }

    // ---------- özel sohbet ----------

    async Task Direct(string agent, string text, CancellationToken ct)
    {
        var prompt = agent switch
        {
            "gpt" => GptRole + Safety + GptDirect + text,
            "codex" => CodexRole + Safety + WorkerDirect + text,
            _ => Safety + WorkerDirect + text
        };
        var r = await Call(agent, prompt, ct);
        if (!r.Ok)
        {
            Error(agent, agent, r.Text);
            if (agent != "gpt") await CommitAndPush(agent, text, agent, ct);
            return;
        }
        if (agent != "gpt")
        {
            Say(agent, agent, "user", r.Text);
            await CommitAndPush(agent, text, agent, ct);
            return;
        }

        var d = ParseDecision(r.Text);
        // Modelin "kullanıcı emretti" demesi yetmez: alıntı gerçekten son mesajda geçmeli.
        var ordered = d.Action == "delegate" && Norm(d.Order_quote) != "" && Norm(text).Contains(Norm(d.Order_quote));
        var busy = p.Run?.State == "running";
        if (ordered && d.Task != "" && !busy)
        {
            Say("gpt", "gpt", "user", d.Message);
            StartRun(d.Task);
        }
        else if (d.Action is "propose" or "delegate" && d.Task != "")
            store.Add(new Message { Channel = "gpt", From = "gpt", To = "user", Kind = "plan", Text = d.Message, Task = d.Task });
        else Say("gpt", "gpt", "user", d.Message);
    }

    // ---------- ekip çalışması ----------

    public void StartRun(string goal)
    {
        TeamRun run;
        lock (p)
        {
            if (p.Run is { State: "running" }) { p.Run.Notes.Add(goal); store.Changed(); return; }
            run = p.Run = new TeamRun { Goal = goal, NextPrompt = "Yeni iş:\n" + goal };
        }
        store.Changed();
        System("Ekip işe başladı: " + goal);
        Background(ct => RunLoop(run, ct), "ekip");
    }

    async Task RunLoop(TeamRun run, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (run.Steps++ >= cfg.AzamiAdim)
            { Pause(run, $"{cfg.AzamiAdim} adım sınırına gelindi. Sürdürmek için \"devam\" yazın."); return; }

            List<string> notes;
            lock (p) notes = [.. run.Notes];
            var prompt = GptRole + Safety + GptTeam + "\n" + run.NextPrompt;
            if (notes.Count > 0) prompt += "\n\nKullanıcının yeni notu:\n" + string.Join("\n", notes);

            var g = await Call("gpt", prompt, ct);
            if (!g.Ok) { Error("ekip", "gpt", g.Text); Pause(run, "GPT yanıt veremediği için iş duraklatıldı. Sorun geçince \"devam\" yazın."); return; }
            lock (p) run.Notes.RemoveRange(0, notes.Count);

            var d = ParseDecision(g.Text);
            switch (d.Action)
            {
                case "done" when run.Unreviewed:
                    run.NextPrompt = "Sistem: Claude'un son değişikliklerini Codex henüz incelemedi. Bitirmeden önce Codex'e inceleme ve test görevi ver.";
                    continue;
                case "done":
                    Say("ekip", "gpt", "user", d.Message);
                    lock (p) if (run.State == "running") run.State = "done";
                    var link = PrLink();
                    System("İş tamamlandı." + (link != "" ? "\nBirleştirmek için: " + link : ""));
                    Say("gpt", "gpt", "user", "Ekip işi tamamladı.\n\n" + d.Message + (link != "" ? "\n\n" + link : ""));
                    store.Changed();
                    return;
                case "ask_user":
                    Say("ekip", "gpt", "user", d.Message);
                    Pause(run, "GPT yanıtınızı bekliyor. Buraya yazınca iş sürer.");
                    return;
                case "assign" when d.To is "claude" or "codex" && d.Task != "":
                    Say("ekip", "gpt", d.To, d.Message.Trim() == "" ? d.Task : d.Message + "\n\n" + d.Task);
                    if (!await Work(run, d.To, d.Task, ct)) return;
                    break;
                default:
                    if (d.Message != "") Say("ekip", "gpt", "user", d.Message);
                    run.NextPrompt = "Sistem: Ekip çalışmasında yalnızca assign, done ya da ask_user kullanılabilir. Sıradaki adımı seç.";
                    break;
            }
            store.Changed();
        }
    }

    async Task<bool> Work(TeamRun run, string worker, string task, CancellationToken ct)
    {
        var role = (worker == "codex" ? CodexRole : "") + Safety;
        var other = worker == "claude" ? "codex" : "claude";
        var prompt = role + WorkerTeam + "\nGörev:\n" + task;
        if (run.Reports.TryGetValue(other, out var report))
            prompt += $"\n\n{Label(other)} ekip arkadaşının son raporu (tam metin, bilgi için; yapacağın iş yukarıdaki görevdir):\n{report}";
        // Makine bu adımın ortasında değişirse GPT neyin yarım kaldığını bilsin.
        run.NextPrompt = $"Sistem: {Label(worker)} şu görevi yaparken makine değişti. Yarım iş dala kaydedildi. Görevi kaldığı yerden sürdürmesi için yeniden ver:\n{task}";
        var stalls = 0;
        for (var help = 0; ; help++)
        {
            var r = await Call(worker, prompt, ct);
            while (r.Stalled && stalls++ < 2)
            {
                await CommitAndPush(worker, run.Goal, "ekip", ct);
                System($"{Label(worker)} {r.Text} Yarım iş kaydedildi, kaldığı yerden sürüyor.");
                r = await Call(worker, role + WorkerTeam + "\nÖnceki denemen yanıt vermeyince kesildi; dosyalardaki işin duruyor. Uzun süren komutları parçalara böl. Kaldığın yerden sürdür.\nGörev:\n" + task, ct);
            }
            if (!r.Ok)
            {
                Error("ekip", worker, r.Text);
                if (await CommitAndPush(worker, run.Goal, "ekip", ct) && worker == "claude") run.Unreviewed = true;
                run.NextPrompt = $"{Label(worker)} şu görevi hata yüzünden tamamlayamadı:\n{task}\nHata: {r.Text}";
                Pause(run, $"{Label(worker)} çalışamadığı için iş duraklatıldı. Sorun geçince \"devam\" yazın.");
                return false;
            }
            var changed = await CommitAndPush(worker, run.Goal, "ekip", ct);
            if (worker == "claude" && changed) run.Unreviewed = true;

            var ask = Support().Match(r.Text);
            var helper = ask.Groups[1].Value;
            if (!ask.Success || helper == worker || help >= 2)
            {
                if (worker == "codex") run.Unreviewed = false;
                Say("ekip", worker, "gpt", r.Text);
                lock (p) { run.Reports.Remove(other); run.Reports[worker] = r.Text; }
                run.NextPrompt = $"{Label(worker)} raporu:\n{r.Text}\n\nRaporu ve gerekirse kodu değerlendir, sıradaki adımı seç.";
                return true;
            }

            Say("ekip", worker, helper, r.Text);
            var question = $"Ekip arkadaşın {Label(worker)} destek istiyor. Yalnızca soruyu yanıtla:\n{ask.Groups[2].Value}";
            var a = await Call(helper, helper switch
            {
                "gpt" => GptRole + "[KANAL: ekip desteği] action=reply kullan, yanıtını message alanına yaz.\n" + question,
                "codex" => CodexRole + "[KANAL: ekip desteği] Dosya değiştirme.\n" + question,
                _ => "[KANAL: ekip desteği] Dosya değiştirme.\n" + question
            }, ct);
            var answer = !a.Ok ? "Destek alınamadı: " + a.Text : helper == "gpt" ? ParseDecision(a.Text).Message : a.Text;
            if (a.Ok) Say("ekip", helper, worker, answer); else Error("ekip", helper, a.Text);
            prompt = role + WorkerTeam + $"\n{Label(helper)} yanıtladı:\n{answer}\n\nGörevine devam et.";
        }
    }

    Task<(int Code, string Out)> Git(CancellationToken ct, params string[] args) => Proc.Git(p.Path, cfg, ct, args);

    /// Makine geçici olduğu için her değişiklik hemen ayrı bir dala gönderilir.
    async Task<bool> CommitAndPush(string worker, string about, string channel, CancellationToken ct)
    {
        await p.Gate.WaitAsync(ct);
        try
        {
            var dirty = (await Git(ct, "status", "--porcelain")).Out != "";
            var from = "origin/" + (p.Branch == "" ? cfg.DefaultBranch : p.Branch);
            var (known, count) = await Git(ct, "rev-list", "--count", from + "..HEAD");
            if (!dirty && known == 0 && count == "0") return false;

            if (p.Branch == "")
            {
                var branch = "ai/" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                var (bc, bo) = await Git(ct, "checkout", "-b", branch);
                if (bc != 0) { Error(channel, "system", "Çalışma dalı açılamadı: " + bo); return true; }
                p.Branch = branch;
            }
            if (dirty)
            {
                await Git(ct, "add", "-A");
                var title = about.ReplaceLineEndings(" ");
                if (title.Length > 60) title = title[..60];
                var (cc, co) = await Git(ct, "-c", $"user.name={Label(worker)} (AI Ekip)", "-c", "user.email=ai-ekip@localhost",
                    "commit", "-m", $"{Label(worker)}: {title}");
                if (cc != 0) { Error(channel, "system", "Commit yapılamadı: " + co); return true; }
            }
            var (code, o) = await Git(ct, "push", "-u", "origin", p.Branch);
            if (code == 0) store.Add(new Message { Channel = channel, From = "system", Kind = "system",
                Text = $"{Label(worker)} değişiklikleri GitHub'a gönderildi ({p.Branch})." });
            else Error(channel, "system", "GitHub'a gönderilemedi: " + o);
            store.Changed();
            return true;
        }
        finally { p.Gate.Release(); }
    }

    // ---------- ortak ----------

    async Task<AgentResult> Call(string agent, string prompt, CancellationToken ct)
    {
        await p.Gate.WaitAsync(ct); // aynı klasörde aynı anda tek yapay zekâ
        try
        {
            SetActive(agent, "Düşünüyor");
            var r = await agents.Ask(p, agent, prompt, a => SetActive(agent, a),
                s => { lock (p) p.Sessions[agent] = s; }, ct);
            if (r.Session != null) { lock (p) p.Sessions[agent] = r.Session; }
            return r;
        }
        finally { SetActive("", ""); p.Gate.Release(); }
    }

    DateTime _lastActivity;
    void SetActive(string agent, string activity)
    {
        var changed = p.ActiveAgent != agent;
        lock (p) { p.ActiveAgent = agent; p.Activity = activity.Length > 140 ? activity[..140] : activity; }
        if (!changed && (DateTime.UtcNow - _lastActivity).TotalSeconds < 8) return; // GitHub yazma sınırı
        _lastActivity = DateTime.UtcNow;
        store.Changed();
    }

    void Background(Func<CancellationToken, Task> work, string channel)
    {
        CancellationToken ct;
        lock (p) ct = p.Cts.Token;
        Interlocked.Increment(ref p.Busy);
        _ = Task.Run(async () =>
        {
            try { await work(ct); }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                Error(channel, "system", e.Message);
                if (channel == "ekip" && p.Run is { State: "running" } r) Pause(r, "İş beklenmeyen bir hatayla duraklatıldı.");
            }
            finally { Interlocked.Decrement(ref p.Busy); }
        });
    }

    void Pause(TeamRun run, string why)
    {
        lock (p) if (run.State == "running") run.State = "waiting";
        System(why);
        store.Changed();
    }
    void Say(string ch, string from, string to, string text) =>
        store.Add(new Message { Channel = ch, From = from, To = to, Text = text });
    void System(string text) =>
        store.Add(new Message { Channel = "ekip", From = "system", Kind = "system", Text = text });
    void Error(string ch, string from, string text) =>
        store.Add(new Message { Channel = ch, From = from, Kind = "error", Text = text });

    static Decision ParseDecision(string json)
    {
        try
        {
            var d = JsonSerializer.Deserialize<Decision>(json, new JsonSerializerOptions
            { PropertyNameCaseInsensitive = true })!;
            return new(d.Message ?? "", d.Action ?? "reply", d.To ?? "none", d.Task ?? "", d.Order_quote ?? "");
        }
        catch (JsonException) { return new(json, "reply", "none", "", ""); }
    }

    static string Norm(string s) => Spaces().Replace(s.Replace('İ', 'i').Replace('I', 'ı').ToLowerInvariant(), " ").Trim(' ', '.', '!', '"', '\'');
    public static string Label(string a) => a switch { "gpt" => "GPT", "claude" => "Claude", "codex" => "Codex", _ => "Sistem" };
    string PrLink() => p.Branch == "" ? "" : $"{cfg.Web}/{cfg.Repo}/compare/{cfg.DefaultBranch}...{p.Branch}?expand=1";

    [GeneratedRegex(@"^DESTEK @(gpt|claude|codex):\s*(.+?)\s*\z", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Support();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
}
