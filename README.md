# AI Ekip

iPhone'dan yönetilen üç kişilik yapay zekâ ekibi: GPT (yönetici), Claude (yazılımcı), Codex (analist ve test).
Sunucu yoktur: yapay zekâlar GitHub Actions makinelerinde çalışır, yazışmalar özel projenin Issues bölümünde durur.

- `docs/` telefon uygulaması (GitHub Pages)
- `runner/` Actions makinesinde çalışan yönetici program
- `kurulum/` bir kerelik kurulum: `powershell -ExecutionPolicy Bypass -File .\kurulum\kur.ps1`

## Kurallar

- GPT / Claude / Codex sekmesi: yalnızca yazdığınız yanıt verir.
- GPT işi ekibe ancak siz açıkça isterseniz ya da "Ekibe yaptır" düğmesine basarsanız verir.
- Ekip sekmesi: bütün yazışmalar. Buraya yazdığınız iş doğrudan ekibe verilir.
- Değişiklikler `ai/...` dalına gider, ana dala dokunulmaz.
- Makine son mesajdan 4 dakika sonra kapanır.

Bu depo herkese açıktır; anahtar ya da özel bilgi koymayın.
