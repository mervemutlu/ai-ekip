# AI Ekip kurulumu: bir kez calistirilir. Sifre ve anahtarlar yalnizca GitHub'in sifreli Secrets bolumune gider.
param([string]$Proje = 'mervemutlu/binance', [switch]$YalnizGiris, [switch]$KoduGuncelle)
$ErrorActionPreference = 'Stop'
$sahip, $ad = $Proje -split '/'
$kod = "$sahip/ai-ekip"
$kok = Split-Path $PSScriptRoot -Parent
$env:Path += ";$env:ProgramFiles\GitHub CLI;$env:LOCALAPPDATA\Programs\OpenAI\Codex\bin;$env:USERPROFILE\.local\bin"

function Write-Step($t) { Write-Host "`n== $t" -ForegroundColor Cyan }
function Assert-Ok($t) { if ($LASTEXITCODE -ne 0) { throw $t } }
function Test-Gh { $e = $ErrorActionPreference; $ErrorActionPreference = 'SilentlyContinue'; $null = & gh @args 2>$null; $ok = $LASTEXITCODE -eq 0; $ErrorActionPreference = $e; $ok }

Write-Step 'GitHub aracı'
if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
    winget install --id GitHub.cli -e --accept-source-agreements --accept-package-agreements
    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw 'GitHub aracı kurulamadı. https://cli.github.com adresinden kurup yeniden deneyin.' }
}

Write-Step "GitHub girişi ($sahip hesabı)"
if (-not (Test-Gh auth switch --user $sahip)) {
    Write-Host "Açılan sayfada $sahip hesabıyla giriş yapın (başka hesap açıksa önce ondan çıkın)."
    gh auth login --hostname github.com --git-protocol https --web --scopes 'repo,workflow'
    Assert-Ok 'GitHub girişi tamamlanmadı.'
}
$ben = gh api user --jq .login
if ($ben -ne $sahip) { throw "$ben hesabıyla giriş yapıldı; $sahip gerekiyor." }
$bilgi = gh api "repos/$Proje" | ConvertFrom-Json
Assert-Ok "$Proje bulunamadı."
$dal = $bilgi.default_branch
Write-Host "Tamam: $Proje, ana dal: $dal, özel: $($bilgi.private)"
if (-not $bilgi.private) { throw 'Bu proje herkese açık. Yazışmalar ve ChatGPT girişi için depo özel (private) olmalı.' }
if ($YalnizGiris) { return }

Write-Step "Uygulama kodu ($kod)"
$kodVar = Test-Gh api "repos/$kod"
if (-not $kodVar) {
    Write-Host 'Telefon ekranı ücretsiz yayınlansın diye HERKESE AÇIK bir ai-ekip deposu oluşturulacak.'
    Write-Host 'İçinde yalnızca uygulama kodu olur; projeniz, yazışmalarınız ve anahtarlarınız olmaz.'
    if ((Read-Host 'Oluşturulsun mu? (e/h)') -ne 'e') { throw 'Vazgeçildi.' }
    gh repo create $kod --public | Out-Null
    Assert-Ok 'ai-ekip deposu oluşturulamadı.'
}
# Uygulama kodu bütün projeler için ortaktır; yeni proje eklerken yayındaki kodun üzerine yazılmaz.
if (-not $kodVar -or $KoduGuncelle) {
$gecici = Join-Path $env:TEMP ('ai-ekip-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $gecici | Out-Null
try {
    robocopy $kok $gecici /E /XD bin obj .git /NFL /NDL /NJH /NJS | Out-Null
    $kimlik = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("x-access-token:$(gh auth token --user $sahip)"))
    $env:GIT_CONFIG_COUNT = '1'; $env:GIT_CONFIG_KEY_0 = 'http.https://github.com/.extraheader'; $env:GIT_CONFIG_VALUE_0 = "AUTHORIZATION: basic $kimlik"
    git -C $gecici init -q -b main; Assert-Ok 'git init olmadı.'
    git -C $gecici add -A; Assert-Ok 'git add olmadı.'
    git -C $gecici -c user.name=$sahip -c "user.email=$sahip@users.noreply.github.com" commit -q -m 'AI Ekip'; Assert-Ok 'Commit olmadı.'
    git -C $gecici push -q --force "https://github.com/$kod.git" main; Assert-Ok 'Kod gönderilemedi.'
}
finally {
    Remove-Item Env:GIT_CONFIG_COUNT, Env:GIT_CONFIG_KEY_0, Env:GIT_CONFIG_VALUE_0 -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force $gecici
}
}
if (-not (Test-Gh api "repos/$kod/pages")) {
    gh api -X POST "repos/$kod/pages" -f 'source[branch]=main' -f 'source[path]=/docs' | Out-Null
    Assert-Ok 'Telefon sayfası yayınlanamadı.'
}

Write-Step 'Yazışma konuları'
gh label create ai-ekip --repo $Proje --color 5319e7 --force | Out-Null
Assert-Ok 'Etiket oluşturulamadı. Depoda Issues kapalı olabilir.'
$var = @(gh api "repos/$Proje/issues?labels=ai-ekip&state=all&per_page=100" --jq '.[].title')
$orta = [char]0x00B7
foreach ($k in 'Ekip', 'GPT', 'Claude', 'Codex') {
    # Baslik ASCII disi karakter icerdigi icin kiyas sondaki adla yapilir.
    if (-not ($var | Where-Object { $_ -like "AI Ekip*$k" -and $_.Length -gt "AI Ekip $k".Length })) {
        gh issue create --repo $Proje --title "AI Ekip $orta $k" --label ai-ekip --body 'AI Ekip yazışmaları' | Out-Null
        Assert-Ok "$k konusu oluşturulamadı."
    }
}

Write-Step 'Claude girişi'
Write-Host 'Tarayıcıda izin verin. Sonunda ekranda görünen sk-ant-oat... anahtarını kopyalayın.'
claude setup-token
Write-Host 'Kopyaladığınız Claude anahtarını yapıştırıp Enter''a basın (yazı görünmez):'
gh secret set CLAUDE_CODE_OAUTH_TOKEN --repo $Proje; Assert-Ok 'Claude anahtarı kaydedilemedi.'

Write-Step 'ChatGPT girişi (bu bilgisayardakinden ayrı bir giriş)'
$ch = Join-Path $env:TEMP ('codex-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $ch | Out-Null
$eski = $env:CODEX_HOME
try {
    $env:CODEX_HOME = $ch
    [IO.File]::WriteAllText("$ch\config.toml", 'cli_auth_credentials_store = "file"')
    codex login; Assert-Ok 'ChatGPT girişi tamamlanmadı.'
    if (-not (Test-Path "$ch\auth.json")) { throw 'ChatGPT giriş dosyası oluşmadı.' }
    cmd /c "gh secret set CODEX_AUTH_JSON --repo $Proje < `"$ch\auth.json`""; Assert-Ok 'ChatGPT girişi kaydedilemedi.'
}
finally { $env:CODEX_HOME = $eski; Remove-Item -Recurse -Force $ch }

Write-Step 'GitHub anahtarları'
Write-Host "Açılan sayfada anahtar oluşturacaksınız. Only select repositories > $ad"
Write-Host "  1) Ad: ekip-makine-$ad   Repository permissions: Secrets = Read and write"
Write-Host '  2) Ad: ekip-telefon  Repository permissions: Issues = Read and write'
Write-Host "     ekip-telefon zaten varsa yenisini oluşturmayın: github.com/settings/personal-access-tokens > ekip-telefon > Edit"
Write-Host "     ile depo listesine $ad ekleyin. Regenerate demeyin; telefondaki anahtar aynı kalır."
Start-Process 'https://github.com/settings/personal-access-tokens/new'
Write-Host 'ekip-makine anahtarını yapıştırıp Enter''a basın (yazı görünmez):'
gh secret set EKIP_PAT --repo $Proje; Assert-Ok 'Anahtar kaydedilemedi.'
Write-Host 'ekip-telefon anahtarını buraya YAZMAYIN; telefondaki uygulamaya gireceksiniz.'

Write-Step "Çalışma dosyası ($Proje)"
$yol = "repos/$Proje/contents/.github/workflows/ai-ekip.yml"
$icerik = [Convert]::ToBase64String([IO.File]::ReadAllBytes("$PSScriptRoot\ai-ekip.yml"))
$ek = @()
if (Test-Gh api $yol) { $ek = @('-f', "sha=$(gh api $yol --jq .sha)") }
gh api -X PUT $yol -f 'message=AI Ekip kurulumu' -f "content=$icerik" -f "branch=$dal" @ek | Out-Null
Assert-Ok "Çalışma dosyası $dal dalına eklenemedi."

Write-Host "`nKurulum bitti." -ForegroundColor Green
Write-Host "iPhone'da Safari'den açın: https://$sahip.github.io/ai-ekip/"
Write-Host "Uygulamada üstteki proje adına dokunup $Proje projesini seçin."
