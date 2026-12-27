using System.Text;

// GitHub Actions makinesinde çalışır: bekleyen mesajları işler, bir süre yenisi gelmezse kapanır.
Console.OutputEncoding = Encoding.UTF8;
var cfg = new EkipConfig();
var store = new Store(cfg);
await store.Load();
var p = store.Project;
var engine = new Engine(store, new Agents(cfg), cfg);
await engine.PrepareWorkspace();

var started = DateTime.UtcNow;
var lastBusy = DateTime.UtcNow;
var first = true;
while (true)
{
    try
    {
        foreach (var m in await store.Poll())
        {
            await store.Seen(m.Id);
            lastBusy = DateTime.UtcNow;
            if (m.Stop) engine.Stop();
            else if (m.Decide != 0)
            {
                if (m.Approve && await store.PlanTask(m.Decide) is { } task) engine.StartRun(task);
            }
            else if (m.Text != "") engine.UserMessage(m.Channel, m.Text, m.Id);
        }
        engine.KotaUyan();
        if (first) { first = false; engine.ResumeIfInterrupted(); store.Changed(); }
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
    {
        Console.WriteLine("GitHub okunamadı: " + e.Message);
    }

    var now = DateTime.UtcNow;
    if (Volatile.Read(ref p.Busy) > 0) lastBusy = now;
    else if ((now - lastBusy).TotalMinutes >= cfg.BostaDakika) break;
    if ((now - started).TotalMinutes >= cfg.AzamiDakika)
    {
        // Makinenin süresi doluyor: yarım işi gönder, yeni makinede kaldığı yerden sürdür.
        if (await engine.Suspend()) await store.Continue();
        break;
    }
    await Task.Delay(3000);
}
await engine.SaveLeftovers();
await store.Flush();
