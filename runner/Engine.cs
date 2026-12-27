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
    Türkçe, anlaşılır ve EKSİKSİZ yaz. Kullanıcı yazılımcı değil: ne yaptığını, neden yaptığını, sonucu rakamlarıyla ve kalanı atlamadan anlat; teknik terimi geçtiği yerde açıkla. Uzun yanıtı başlık ve maddelerle böl, tablo kullanma. Aynı şeyi tekrarlayarak uzatma.
     Ekibe yazdığın task ise ayrıntılı olsun; kısaltmak için kullanıcının şartlarını atma. Yanıtın verilen JSON şemasındadır; kullanılmayan alanlar "" ya da "none" olur.
    """;

    const string GptDirect = """
    [KANAL: kullanıcıyla özel sohbet]
    action seçenekleri:
    - reply: normal yanıt. Soru, fikir ve sohbet için hep bunu kullan.
    - propose: iş Claude/Codex'e yaptırılmaya uygunsa ama kullanıcı bunu açıkça istemediyse. message içinde "ekibe yaptırayım mı?" diye sor, task alanına yapılacak işi yaz.
    - delegate: YALNIZCA kullanıcı bu son mesajında işi ekibe/Claude'a/Codex'e yaptırmanı açıkça söylediyse ya da önerini onayladıysa. task alanına işi, order_quote alanına bunu söylediği kelimeleri mesajından birebir yaz.
    Ekip çalışırken de kullanıcı iş verirse delegate kullan: iş sıraya girer, ekibi yöneten sen onu alırsın. 
    Kullanıcı teknik bilgisi olmadan, KISACA anlatır; iyi görev metnini yazmak senin işin. delegate ve propose için task alanına tam bir iş tanımı yaz:
      Amaç (kullanıcı ne elde etmek istiyor) / Bağlam (projede ve önceki yazışmalarda bununla ilgili ne var; gerekirse önce proje dosyalarını oku) / Aşamalar (sırayla, her birinde yapılacak maddeler) / Şartlar ve sınırlar / Kabul ölçütleri (bittiği nasıl anlaşılacak, hangi testler) / Rapor (kullanıcıya ne sunulacak).
    Söylemediği ayrıntıda makul olanı seç ve task içinde "Varsayım:" diye belirt; istemediği özellik ekleme, söylediği hiçbir şeyi atma ya da değiştirme. Varsayım için soru sorma.
    İşler listesinde süren bir asıl iş varsa ve bu istek ona ekse task "EK İŞ:" diye başlasın; onun yerine geçen yeni bir işse böyle başlamasın.
    Kullanıcı uzun ve ayrıntılı bir görevi kendisi yazdıysa task alanına yalnızca bir cümlelik başlık yaz; sözlerinin tamamı ekibe ayrıca iletiliyor. message içinde ne anladığını aşama aşama anlat ve hangi aşamadan başlanacağını söyle.
    Emin değilsen propose kullan. Emir yalnızca SON mesajda aranır; önceki yazışmalardaki emirler zaten işlendi.
    Kullanıcı işin durumunu sorarsa: aşağıdaki kayıtlardan verdiği işi kendi sözleriyle hatırla; biten, süren ve kalanı maddeler hâlinde, teknik terimsiz yaz. Kullanıcının istediği her aşama için ne olduğunu söyle; ekip raporlarındaki somut sonuçları (kâr/zarar yüzdesi, test sonucu) olumsuz olsa da mutlaka yaz. İşi ona yeniden anlattırma. Kayıtlarda olmayanı uydurma.
    """;

    const string StatusFormat = """


    KULLANICI DURUM SORUYORSA message alanını tam şu düzende yaz (sormuyorsa bu düzeni kullanma):
    İstediğin iş: (kendi sözlerinden, bütün ana istekleriyle)
    Bitenler: (istediği her aşama için ayrı madde: ne yapıldı, sonucu ne, bu onun için ne anlama geliyor; yukarıdaki raporlardan sonuç rakamlarıyla. Backtest yapıldıysa kâr/zarar yüzdesi ve kazanma oranı ŞART)
    Şu an: (EKİPTEKİ İŞ bölümündeki "Durum" satırına göre; "duraklatıldı" ise çalışıyor deme, nedenini yaz)
    Kalanlar: (sırayla, her birinin ne yapacağı ve neden gerektiğiyle)
    Senden beklenen: (tek cümle; yoksa "Bir şey yapman gerekmiyor")
    """;

    const string GptTeam = """
    [KANAL: ekip çalışması] Kullanıcı başında değil; işi ekipçe bitirin.
    action seçenekleri:
    - assign: to alanına claude ya da codex, task alanına kabul ölçütleriyle birlikte net görev yaz. Tek seferde tek görev. Kullanıcının işi aşamalıysa message "Aşama N:" diye başlasın; task o aşamada kullanıcının saydığı BÜTÜN maddeleri içersin.
    Aşamaları kullanıcının sırasıyla yürüt. Önceden yapılmış iş bir aşamayı karşılıyorsa sayılır, karşılamayan maddeleri eksik say. Kullanıcının istemediği yan işlere (ek doğrulama altyapısı, biçim düzeltmesi gibi) en fazla bir görev ayır, sonra sıradaki aşamaya geç.
    - done: kullanıcının sözlerindeki BÜTÜN aşamalar bitti (koşulu gerçekleşen "olumsuz olursa 2. adım" gibi aşamalar dahil), Codex inceledi ve testler geçti. Yarım kalan ya da başlanmamış aşama varken done YASAK; onu assign ile ver. message alanına kullanıcı için ayrıntılı sonuç raporu yaz (her aşamada ne yapıldı, sonuç rakamları, ne işe yaradığı, bilinen eksikler, sıradaki öneri); doğrulanmamış şeyi doğrulanmış gibi yazma.
    - ask_user: yalnızca kullanıcısız ilerlemek imkânsızsa (gizli anahtar, ödeme, geri alınamaz karar). Diğer kararları kendin ver.
    Kullanıcıya "hangi iş" diye ASLA sorma: iş aşağıda yazılı. Bir makineden diğerine geçince ya da "devam" denince: önce ekibin son yazışmalarından hangi aşamaların bittiğini belirle, bitmiş aşamayı TEKRARLATMA, yarım kalan ya da sıradaki ilk adımı assign ile ver.
    Çalışma klasörünün sana salt okunur olması normaldir ve engel değildir: dosya değiştirmeyi Claude, komut ve test çalıştırmayı Codex yapabilir. Bunlar için kullanıcıya sorma, assign kullan.
    Claude, Codex ve GPT ekip oturumlarının kullanımını ölçme, %80'de durma, saatte bir bakma ve %50'nin altında sürdürme kuralını bu ekibi çalıştıran sistem uyguluyor. Bunu proje kodunda arama, eksik ya da engel sayma, kullanıcıya sorma; aşamanın geri kalanı bittiyse sonrakine geç.
    Kodlama Claude'un, inceleme/test/güvenlik Codex'in işi. Commit ve push'u sistem yapıyor, görev olarak verme.
    """;

    const string Safety = """
    Gerçek para ya da gerçek hesapla işlem yapma: canlı borsa emri verme, para çekme; testlerde sahte veri ya da test ağı kullan. Gizli anahtar isteme, yazma, gösterme.

    """;

    const string WorkerTeam = """
    [KANAL: ekip çalışması] Görevi proje yöneticisi GPT veriyor. Kullanıcı başında değil, ona soru sorma.
    Commit, push ya da dal değişikliği yapma; sistem yapıyor. Sonunda ne yaptığını, neyi çalıştırıp doğruladığını ve kalan sorunları eksiksiz raporla.
    Takılırsan bir ekip arkadaşından destek isteyebilirsin: yanıtının EN SON satırı tam olarak "DESTEK @claude: soru", "DESTEK @codex: soru" ya da "DESTEK @gpt: soru" olsun.
    """;

    const string WorkerDirect = """
    [KANAL: kullanıcıyla özel sohbet] Yalnızca kullanıcıyla konuşuyorsun; diğer yapay zekâlara iş verme, destek isteme.
    Dosya değiştirirsen commit ve push'u sistem ayrı bir dala yapar; kendin yapma.
    Kullanıcının mesajı:
    """;

    const string CodexRole = """
    Sen üç kişilik bir yapay zekâ ekibinde analist ve test uzmanısın (Codex). Yönetici GPT, yazılımcı Claude.
    Kodu inceler, testleri çalıştırır, hata ve güvenlik açığı ararsın; gerekirse düzeltirsin. Türkçe, anlaşılır ve EKSİKSİZ yaz. Kullanıcı yazılımcı değil: ne yaptığını, neden yaptığını, sonucu rakamlarıyla ve kalanı atlamadan anlat; teknik terimi geçtiği yerde açıkla. Uzun yanıtı başlık ve maddelerle böl, tablo kullanma. Aynı şeyi tekrarlayarak uzatma.
    Yalnızca çalışma klasöründe kal, dışındaki klasörleri gezme. Commit ve push yapamazsın (.git sana kapalı); bunları sistem yapar.
    """;

    // ---------- kullanıcıdan gelenler ----------

    public void UserMessage(string channel, string text, long id = long.MaxValue)
    {
        if (channel != "ekip") { Background(ct => Direct(channel, text, id, ct), channel); return; }
        lock (p)
        {
            if (Join(text, text)) return;
        }
        StartRun(text);
    }

    /// Açık bir iş varsa kullanıcının sözünü ona katar. Uzun mesaj yeni asıl iş olarak kalıcı saklanır, yalnızca not olarak geçip gitmez.
    bool Join(string words, string note)
    {
        lock (p)
        {
            if (p.Run is not { State: "running" or "waiting" } r) return false;
            if (words.Length > Project.LongJob)
            {
                p.AddJob(words);
                if (words.StartsWith(Project.Extra)) note = "Kullanıcı asıl işe ek iş verdi; metni işler listesinin sonunda. Asıl işi bırakma; eki uygun sıraya koy ve mutlaka yaptır.";
                else { r.Goal = GoalFor(words, note); note = NewJobNote; }
            }
            r.Notes.Add(note);
            var paused = r.State == "waiting";
            if (paused)
            {
                r.State = "running"; r.Steps = 0;
                _started = true;
                Background(ct => RunLoop(r, ct), "ekip");
            }
            store.Changed();
            return true;
        }
    }

    public const string NewJobNote = "Kullanıcı yeni asıl işi verdi; tam metni yukarıdaki işler listesinin sonunda. 1. aşamadan başlayarak sırayla kontrol et: aşamanın istediği çıktı ekibin yazışmalarında ya da projede yoksa o aşama YAPILMAMIŞTIR; ilk yapılmamış aşamayı ver, sonrakine atlama. Bu iş öncekilerin yerine geçer: önceden sırada bekleyen ya da yarım kalan görev bu aşamalardan birinin maddesi değilse onu bırak. Eski özet ve görevlerdeki kapsam sınırları da ('şunu yapma', 'kapsam dışı') kalktı; yalnızca kullanıcının sözlerindeki aşamalar ve şartlar geçerlidir.";

    /// Uzun iş özetlenmez: başlığı gösterilir, tamamı işler listesinden okunur.
    public static string GoalFor(string words, string summary)
    {
        if (words.Length <= Project.LongJob) return summary;
        var title = words.Split('\n').Select(l => l.Trim(' ', '#', '*')).First(l => l != "");
        return (title.Length > 160 ? title[..160] + "…" : title) + " (tam metin: kullanıcının sözleri)";
    }

    public void Stop()
    {
        lock (p)
        {
            p.Cts.Cancel();
            p.Cts = new();
            if (p.Run is { State: "running" or "waiting" }) p.Run.State = "stopped";
            p.KotaBekle = null;
        }
        System("Durduruldu.");
        store.Changed();
    }

    /// Önceki makine iş sürerken kapandıysa kaldığı yerden sürdürür.
    public void ResumeIfInterrupted()
    {
        // Az önce gelen mesaj işi zaten başlatmışsa ikinci kez başlatma.
        if (_started) return;
        if (p.Run is { State: "running" } r) { _started = true; Background(ct => RunLoop(r, ct), "ekip"); }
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

    async Task Direct(string agent, string text, long id, CancellationToken ct)
    {
        if (await SohbetDolu(agent, ct)) return;
        var past = "\nBu sekmedeki önceki yazışmalar (bilgi için):\n" + await store.Recent(agent, 14, id);
        if (agent == "gpt") past += await TeamStatus();
        var prompt = agent switch
        {
            "gpt" => GptRole + Safety + GptDirect + past + StatusFormat + "\n\nKullanıcının mesajı:\n" + text,
            "codex" => CodexRole + Safety + past + "\n\n" + WorkerDirect + text,
            _ => Safety + past + "\n\n" + WorkerDirect + text
        };
        var r = await Call(agent, prompt, ct, () => Dolu(cfg.KotaDur).Length > 0);
        if (r.Kota)
        {
            if (agent != "gpt") await CommitAndPush(agent, text, agent, ct);
            SohbetUyar(agent, Dolu(cfg.KotaDur), "Yanıt yarıda kesildi, yapılan kısım kaydedildi.");
            return;
        }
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
        if (ordered && d.Task != "")
        {
            // Kısa istekte ekibin iş tanımı GPT'nin yazdığı görevdir; kullanıcının kendi sözleri de yanında saklanır.
            var open = p.Run is { State: "running" or "waiting" };
            if (!open && d.Task.StartsWith(Project.Extra)) d = d with { Task = d.Task[Project.Extra.Length..].Trim() }; // eklenecek açık iş yok
            var brief = text.Length > Project.LongJob ? text
                : (d.Task.StartsWith(Project.Extra) ? Project.Extra + "\n" : "") + $"Kullanıcının sözleri: {text}\n\nGPT'nin hazırladığı iş tanımı:\n{d.Task}";
            Say("gpt", "gpt", "user", d.Message + (brief == text ? "" : "\n\nEkibe yazdığım görev:\n\n" + d.Task));
            if (Join(brief, brief)) System("Kullanıcının GPT'ye verdiği iş ekibe iletildi.");
            else StartRun(d.Task, brief);
        }
        else if (d.Action is "propose" or "delegate" && d.Task != "")
            store.Add(new Message { Channel = "gpt", From = "gpt", To = "user", Kind = "plan", Text = d.Message, Task = d.Task });
        else Say("gpt", "gpt", "user", d.Message);
    }

    string JobList()
    {
        lock (p) return p.Jobs.Count == 0 ? "" : "\n\nKULLANICININ VERDİĞİ İŞLER (kendi sözleriyle, eskiden yeniye). \"EK İŞ:\" diye başlamayan EN SONDAKİ uzun iş asıl iştir, \"EK İŞ:\" olanlar ona eklenir; eskilerle çelişirse o geçerlidir. Kısa onaylar ve \"devam\" gibi mesajlar asıl işi değiştirmez:\n"
            + string.Join("\n---\n", p.Jobs);
    }

    async Task<string> TeamStatus()
    {
        if (p.Run is not { } run) return JobList() + "\n\nEkipte bugüne kadar verilmiş iş yok.";
        var state = run.State switch { "running" => "sürüyor", "waiting" => p.KotaBekle is { } k ? $"kullanım sınırı yüzünden durdu, saat {Saat(k)} gibi yeniden bakılıp %{cfg.KotaDevam:0} altına inince kendiliğinden sürecek" : "duraklatıldı, kullanıcıyı bekliyor", "done" => "tamamlandı", _ => "durduruldu" };
        var now = p.ActiveAgent is "claude" or "codex" ? $" Şu an çalışan: {Label(p.ActiveAgent)} ({p.Activity})." : "";
        return JobList() + $"\n\nEKİPTEKİ İŞ\nDurum: {state}.{now}\nİşin tanımı:\n{run.Goal}\n\nEkibin son yazışmaları:\n{await store.Recent("ekip", 26)}";
    }

    // ---------- ekip çalışması ----------

    public void StartRun(string goal, string? words = null)
    {
        if (Join(words ?? goal, words ?? goal)) return; // açık iş varken yenisi onu silmez
        lock (p)
        {
            p.AddJob(words ?? goal);
            goal = GoalFor(words ?? goal, goal);
        }
        TeamRun run;
        lock (p)
        {
            if (p.Run is { State: "running" }) { p.Run.Notes.Add(goal); store.Changed(); return; }
            run = p.Run = new TeamRun { Goal = goal, NextPrompt = "Yeni iş:\n" + goal };
        }
        store.Changed();
        System("Ekip işe başladı: " + goal);
        _started = true;
        Background(ct => RunLoop(run, ct), "ekip");
    }

    bool _started; // bu makinede ekip işi başlatıldı mı (yalnızca ana döngüden değişir)
    async Task RunLoop(TeamRun run, CancellationToken ct)
    {
        // Makine değişmiş olabilir: ilk adımda önceki yazışmalar da verilir.
        var past = "\n\nKullanıcının GPT ile son yazışmaları (bilgi için):\n" + await store.Recent("gpt", 10)
            + "\n\nEkibin son yazışmaları (bilgi için):\n" + await store.Recent("ekip", 26);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (run.Steps++ >= cfg.AzamiAdim)
            { Pause(run, $"{cfg.AzamiAdim} adım sınırına gelindi. Sürdürmek için \"devam\" yazın."); return; }

            List<string> notes;
            lock (p) notes = [.. run.Notes];
            var prompt = GptRole + Safety + GptTeam + JobList() + "\n\nBu çalışma başlarken yazdığın özet (işin kendisi kullanıcının sözleridir; ikisi çelişirse kullanıcının sözleri geçerlidir. 'Bu aşamada yapma' gibi sınırlar o aşama bitince kalkar):\n" + run.Goal + past + "\n\nŞimdi:\n" + run.NextPrompt;
            if (notes.Count > 0) prompt += "\n\nKullanıcının yeni notu:\n" + string.Join("\n", notes);

            if (await TeamCall(run, "gpt", prompt, ct) is not { } g) { run.Steps--; return; }
            past = "";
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
        run.NextPrompt = $"Sistem: {Label(worker)} şu görevi yaparken iş yarıda kaldı (makine değişti ya da kullanım sınırı beklendi). Yarım iş dala kaydedildi. Görevi kaldığı yerden sürdürmesi için yeniden ver:\n{task}";
        // Çalışanlar işi yalnızca GPT'nin özetinden değil, kullanıcının kendi sözlerinden de bilsin.
        string job; lock (p) job = p.MainJob;
        if (job != "") prompt += "\n\nKULLANICININ ASIL İSTEĞİ (kendi sözleri; bağlam ve şartlar için. Şu an yapacağın iş yalnızca yukarıdaki görevdir, ama bu şartlarla çelişme):\n" + job;
        async Task<bool> Yarim()
        {
            if (await CommitAndPush(worker, run.Goal, "ekip", ct) && worker == "claude") run.Unreviewed = true;
            store.Changed();
            return false;
        }
        var stalls = 0;
        for (var help = 0; ; help++)
        {
            if (await TeamCall(run, worker, prompt, ct) is not { } r) return await Yarim();
            while (r.Stalled && stalls++ < 2)
            {
                await CommitAndPush(worker, run.Goal, "ekip", ct);
                System($"{Label(worker)} {r.Text} Yarım iş kaydedildi, kaldığı yerden sürüyor.");
                if (await TeamCall(run, worker, role + WorkerTeam + "\nÖnceki denemen yanıt vermeyince kesildi; dosyalardaki işin duruyor. Uzun süren komutları parçalara böl. Kaldığın yerden sürdür.\nGörev:\n" + task, ct) is not { } again) return await Yarim();
                r = again;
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
            if (await TeamCall(run, helper, helper switch
            {
                "gpt" => GptRole + "[KANAL: ekip desteği] action=reply kullan, yanıtını message alanına yaz.\n" + question,
                "codex" => CodexRole + "[KANAL: ekip desteği] Dosya değiştirme.\n" + question,
                _ => "[KANAL: ekip desteği] Dosya değiştirme.\n" + question
            }, ct) is not { } a) return await Yarim();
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

    // ---------- kullanım sınırı ----------

    static string Saat(DateTimeOffset t) => t.ToOffset(TimeSpan.FromHours(3)).ToString("HH:mm");
    static string Yaz(IEnumerable<Pencere> w) => string.Join(", ", w.Select(x => $"{x.Ad} %{x.Yuzde:0}"));

    /// Çalışmayı durduran pencereler. Kural oturum yüzdesinedir; ChatGPT devre dışıysa onunkine bakılmaz.
    Pencere[] Dolu(double sinir) => [.. agents.Kota.Oku("Claude").Concat(p.ChatGpt == "" ? agents.Kota.Oku("ChatGPT") : [])
        .Where(w => w.Oturum ? w.Yuzde >= sinir : w.Kim == "Claude" && w.Yuzde >= cfg.KotaHafta)];

    /// ChatGPT'nin uzun (aylık) hakkı dolduysa GPT ve Codex'in işini Claude'a verir, yenilenince geri alır.
    async Task ChatGptBak(CancellationToken ct)
    {
        var okundu = await agents.Kota.ChatGptOku(false, ct);
        var uzun = agents.Kota.Oku("ChatGPT").Where(w => !w.Oturum).ToArray();
        string eski, yeni;
        lock (p)
        {
            eski = p.ChatGpt;
            var sinir = eski == "dolu" ? cfg.KotaDevam : cfg.KotaDur;
            yeni = p.ChatGpt = !okundu ? (eski == "" ? "okunamadı" : eski) : uzun.Any(w => w.Yuzde >= sinir) ? "dolu" : "";
        }
        if (eski == yeni) return;
        System(yeni == "" ? "ChatGPT yeniden kullanılabiliyor; GPT ve Codex işlerinin başına döndü."
            : (yeni == "dolu" ? Yaz(uzun) + $" oldu ({uzun.Max(w => w.Sifirlanir).ToOffset(TimeSpan.FromHours(3)):dd.MM.yyyy} tarihinde yenilenecek)." : "ChatGPT kullanım yüzdesi okunamadı.")
              + " O zamana kadar GPT ve Codex'in işini Claude yapıyor.");
        store.Changed();
    }

    /// Biri %80'e geldiyse ekibi durdurur; durmuşsa hepsi %50'nin altına inmeden başlatmaz. Durduysa true.
    async Task<bool> KotaDurdur(TeamRun run, CancellationToken ct)
    {
        await ChatGptBak(ct);
        var bekliyordu = p.KotaBekle != null;
        var okundu = await agents.Kota.ClaudeOku(bekliyordu ? 0 : 20, ct);
        var dolu = Dolu(bekliyordu ? cfg.KotaDevam : cfg.KotaDur);
        if (okundu && dolu.Length == 0)
        {
            if (!bekliyordu) return false;
            lock (p) p.KotaBekle = null;
            System($"{Yaz(agents.Kota.Oku("Claude").Concat(p.ChatGpt == "" ? agents.Kota.Oku("ChatGPT") : []).Where(w => w.Oturum))}. Kullanım sınırın altına indi, ekip kaldığı yerden sürüyor.");
            store.Changed();
            return false;
        }
        // Kullanıcı beklerken yazdıysa saatlik kontrol ileri atılmaz.
        var sonra = p.KotaBekle is { } k && k > DateTimeOffset.UtcNow ? k : DateTimeOffset.UtcNow.AddMinutes(cfg.KotaDakika);
        lock (p) p.KotaBekle = sonra;
        Pause(run, (okundu ? Yaz(dolu) + (bekliyordu ? ", henüz yeterince düşmedi." : " oldu; üçü de durdu.") : "Claude'un kullanım yüzdesi okunamadı; tahminle devam edilmiyor.")
            + Sifirlanma(dolu) + $" Saat {Saat(sonra)} gibi yeniden bakılacak, %{cfg.KotaDevam:0}'nin altına inince ekip kendiliğinden sürecek.");
        try { await store.KotaGoreviAc(); }
        catch (HttpRequestException e) { Error("ekip", "system", "Saatlik kontrol açılamadı, ekip kendiliğinden başlamayabilir: " + e.Message); }
        return true;
    }

    /// Claude oturumunun ve sınırı aşan diğer pencerelerin sıfırlanma zamanı.
    string Sifirlanma(Pencere[] dolu) => string.Concat(agents.Kota.Oku("Claude").Where(w => w.Oturum).Concat(dolu).DistinctBy(w => w.Ad)
        .Where(w => w.Sifirlanir > DateTimeOffset.UtcNow)
        .Select(w => $" {w.Ad} {w.Sifirlanir.ToOffset(TimeSpan.FromHours(3)):dd.MM.yyyy HH:mm} tarihinde sıfırlanacak."));

    /// Kullanıcı bir sekmeye yazınca o anda bakılır; sınır aşıldıysa yapay zekâ çalıştırılmadan haber verilir.
    async Task<bool> SohbetDolu(string kanal, CancellationToken ct)
    {
        await ChatGptBak(ct);
        await agents.Kota.ClaudeOku(2, ct);
        var dolu = Dolu(cfg.KotaDur);
        if (dolu.Length > 0) SohbetUyar(kanal, dolu, "Mesajınız çalıştırılmadı.");
        return dolu.Length > 0;
    }
    void SohbetUyar(string kanal, Pencere[] dolu, string sonuc) => store.Add(new Message
    {
        Channel = kanal, From = "system", Kind = "system",
        Text = $"Kullanım sınırı aşıldı: {Yaz(dolu)}.{Sifirlanma(dolu)} {sonuc} Kullanım %{cfg.KotaDur:0}'in altına inince yeniden yazın."
    });

    /// Ekip işinde her çağrı buradan geçer. Sınır yüzünden durulduysa null.
    async Task<AgentResult?> TeamCall(TeamRun run, string agent, string prompt, CancellationToken ct)
    {
        if (await KotaDurdur(run, ct)) return null;
        var r = await Call(agent, prompt, ct, () => Dolu(cfg.KotaDur).Length > 0);
        if (!r.Kota) return r;
        await KotaDurdur(run, ct);
        return null;
    }

    /// Bekleme süresi dolduysa yeniden bakar; uygunsa iş sürer.
    public void KotaUyan()
    {
        lock (p)
        {
            if (p.KotaBekle is not { } t || t > DateTimeOffset.UtcNow || p.Run is not { State: "waiting" } r) return;
            r.State = "running"; _started = true;
            Background(ct => RunLoop(r, ct), "ekip");
        }
    }

    async Task<AgentResult> Call(string agent, string prompt, CancellationToken ct, Func<bool>? kotaDoldu = null)
    {
        if (agent != "claude" && kotaDoldu == null) await ChatGptBak(ct);
        var gate = agent == "gpt" ? p.GptGate : p.Gate; // aynı klasörde aynı anda tek yazan
        await gate.WaitAsync(ct);
        try
        {
            SetActive(agent, "Düşünüyor");
            var r = await agents.Ask(p, agent, prompt, a => SetActive(agent, a),
                s => { lock (p) p.Sessions[Agents.Yapan(p, agent)] = s; }, ct, kotaDoldu);
            return r;
        }
        finally { SetActive(agent, null); gate.Release(); }
    }

    DateTime _lastActivity;
    readonly Dictionary<string, string> _active = [];
    void SetActive(string agent, string? activity)
    {
        bool changed;
        lock (p)
        {
            if (activity == null) _active.Remove(agent); else _active[agent] = activity.Length > 140 ? activity[..140] : activity;
            // Ekranda önce işi yapan görünür, GPT ancak tek başınaysa.
            var show = _active.Keys.FirstOrDefault(k => k != "gpt") ?? _active.Keys.FirstOrDefault() ?? "";
            changed = p.ActiveAgent != show;
            p.ActiveAgent = show;
            p.Activity = _active.GetValueOrDefault(show, "");
        }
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
        store.Add(new Message { Channel = ch, From = from, To = to, Text = text + (from is "gpt" or "codex" && p.ChatGpt != "" ? $"\n\n({Label(from)} yerine Claude yazdı.)" : "") });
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
    string PrLink() => p.Branch == "" ? "" : $"{cfg.Web}/{cfg.Kod}/compare/{cfg.DefaultBranch}...{p.Branch}?expand=1";

    [GeneratedRegex(@"^DESTEK @(gpt|claude|codex):\s*(.+?)\s*\z", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Support();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
}
