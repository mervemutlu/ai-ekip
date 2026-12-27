#!/usr/bin/env bash
# ChatGPT girişi. Yenileme anahtarı tek kullanımlıktır: iki makine aynı anda yenilerse giriş düşer.
# Bu yüzden makineler yenileyemeyen bir kopya alır; yenilemeyi yalnızca "yenile" görevi, tek sırada yapar.
#   giris.sh makine  : CODEX_AUTH_JSON'dan yenileme anahtarı çıkarılmış girişi ~/.codex/auth.json'a yazar
#   giris.sh yenile  : bitimine 6 günden az kalmışsa yeniler ve Secrets'a kaydeder (GH_TOKEN: Secrets yazabilen anahtar)
set -euo pipefail
umask 077
json() { perl -MJSON::PP -MMIME::Base64 -e '
  my $is = shift; local $/; my $a = decode_json(<STDIN>); my $t = $a->{tokens} or die "Giriş dosyası beklenen biçimde değil\n";
  if ($is eq "kalan") { my (undef, $p) = split /\./, $t->{access_token}; $p =~ tr{-_}{+/}; print int((decode_json(decode_base64($p . "=" x (-length($p) % 4)))->{exp} - time) / 3600); exit }
  if ($is eq "makine") { $t->{refresh_token} = "bu-makine-yenileyemez" }
  if ($is eq "eskit") { $t->{access_token} = "eski"; $a->{last_refresh} = "2020-01-01T00:00:00Z" } # Codex ilk istekte yeniler
  print encode_json($a)' "$1"; }

case "$1" in
makine)
  mkdir -p ~/.codex
  printf '%s' "$CODEX_AUTH_JSON" | json makine > ~/.codex/auth.json
  echo "ChatGPT girişi hazır, $(json kalan < ~/.codex/auth.json) saat geçerli." ;;
yenile)
  kalan=$(printf '%s' "$CODEX_AUTH_JSON" | json kalan)
  echo "ChatGPT girişinin $kalan saati var."
  if [ "$kalan" -ge "${EKIP_YENILE_SAAT:-144}" ]; then echo "Yenilemek gerekmiyor."; exit 0; fi
  kaydet() { gh secret set CODEX_AUTH_JSON --repo "$GITHUB_REPOSITORY"; }
  # Kaydedemeyeceksek yenileme: yenilenip saklanamayan giriş kaybolur.
  printf '%s' "$CODEX_AUTH_JSON" | kaydet || { echo "Secrets'a yazılamıyor; ekip-makine anahtarının süresi dolmuş olabilir." >&2; exit 1; }
  export CODEX_HOME; CODEX_HOME=$(mktemp -d); trap 'rm -rf "$CODEX_HOME"' EXIT
  echo 'cli_auth_credentials_store = "file"' > "$CODEX_HOME/config.toml"
  printf '%s' "$CODEX_AUTH_JSON" | json eskit > "$CODEX_HOME/auth.json"
  # Yanıtın kendisi önemsiz; önemli olan girişin yenilenip dosyaya yazılması.
  timeout 120 codex exec --skip-git-repo-check -C "$CODEX_HOME" --sandbox read-only "Yalnızca tamam yaz." < /dev/null > /dev/null 2>&1 || true
  yeni=$(json kalan < "$CODEX_HOME/auth.json" 2>/dev/null || echo 0)
  if [ "$yeni" -le "$kalan" ]; then
    echo "ChatGPT girişi yenilenemedi." >&2; exit 1; fi
  for i in 1 2 3 4 5; do if kaydet < "$CODEX_HOME/auth.json"; then echo "Giriş yenilendi, $yeni saat geçerli."; exit 0; fi; sleep $((i * 5)); done
  echo "Yenilenen giriş kaydedilemedi." >&2; exit 1 ;;
esac
