# PubQuiz Engine

Real-time webová aplikace pro pořádání živých hospodských kvízů (lokálně bez internetu na notebooku moderátora i online přes cloudový hosting).

## Hlavní vlastnosti

- **3 striktně oddělené SignalR pohledy (`/screen`, `/host`, `/play`) + Quiz Designer (`/host/designer`):**
  - **`/screen` (Projektor / TV):** Prezentační plátno bez ovládacích prvků – QR kód v lobby (generovaný 100% offline), pravidla, intro kola, samostatný krok přehrání audio/video/YouTube ukázky (`startSeconds`–`endSeconds`) před spuštěním odpočtu, živý odpočet času i bodů v reálném čase, odhalení odpovědi, animovaný žebříček (Framer Motion), stupně vítězů se statistikami večera a horní banner zpráv od moderátora.
  - **`/host` (Moderátor / Admin):** Ovládací pult s načítáním balíčků a jazykových mutací kvízu, stavovým automatem hry, zobrazením možností odpovědí, ovládáním přehrání ukázky před odpočtem, klávesovými zkratkami (`Space`/`→`, `P`, `E`, `Q`, `L`, `B`, `M`, `?`), přehledem odpovědí v reálném čase se serverovým pořadím a latencí, 1-klik přepínačem `Správně` / `½ bodu` / `Špatně`, ruční korekcí bodů, pauzou s úpravou parametrů živé otázky, bonusovými úkoly a bezheslovým párováním projektoru.
  - **`/host/designer` (Quiz Designer):** Vizuální editor kvízů, kol, otázek, médií a překladů s živým testerem překlepů, validací automaticky uznávaných variant a exportem/importem kompletních `.zip` balíčků (JSON + média + překlady).
  - **`/play` (Hráčský klient + Divácký režim):** Připojení přes QR kód nebo 6znakový kód hry, **divácký režim (`Spectator`)** pro spoluhráče pouze pro čtení (včetně QR pozvánky dostupné kdykoli v horní liště), udržení zapnuté obrazovky (Screen Wake Lock), perzistentní `teamToken` (JWT) pro okamžité znovupřipojení, podpora `MultipleChoice`, `TextInput` (Levenshtein + diakritika) a `Ordering` (drag & drop optimalizovaný pro mobily), zobrazení odeslané odpovědi až do odhalení a oba režimy **Finálového žolíka** (`OnDemand` i `PreSelect`, výhradně ve finálových kolech).
- **Zero-setup perzistence a odolnost:** Žádná externí databáze. Kvízy jsou v `./quizzes/<quiz-id>/`, aktivní hra se atomicky ukládá po každém přechodu stavu do `./state/active-session.json` (při pádu uprostřed otázky se obnoví v pozastaveném stavu se zachovaným zbývajícím časem).
- **Bezpečnost a HTTPS:** Automatický lokální **HTTPS** (`https://<LAN-IP>:5443`) s přesměrováním z HTTP (`:5080`), generovaný X.509 certifikát (TLS 1.2/1.3) pro `localhost` i aktuální LAN IP, silné heslo moderátora uložené výhradně jako **PBKDF2-SHA256 hash**, volitelné **2FA (TOTP)**, bezheslové párování projektoru (6znakový párovací kód schválený v `/host` nebo jednorázový 5min odkaz), role-based JWT tokeny (`Host`, `Screen`, `Player`, `Spectator`), per-IP rate limiting + globální exponenciální uzamčení proti brute-force, bezpečnostní hlavičky (CSP, HSTS, Fetch Metadata, `X-Frame-Options`, `nosniff`, sandbox na média) a validace nahraných souborů. Správné odpovědi a poznámky moderátora se nikdy neposílají na `/screen` ani `/play` před stavem `QuestionReveal`.
- **Přístupnost a vzhled:** WCAG 2.1 úroveň A+, světlý i tmavý režim s přepínačem respektující systémové preference (`light-dark()` + `<meta name="color-scheme">`), čeština jako výchozí jazyk s připraveným přepínačem `CZ`/`EN`.

---

## Rychlé spuštění (Windows, macOS i Linux)

### Požadavky
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [Node.js 20+](https://nodejs.org/) a [pnpm](https://pnpm.io/installation)

### 1. Jednorázové sestavení a spuštění (produkční/lokální režim)
MSBuild automaticky a multiplatformně spustí `pnpm install` a `pnpm run build` a výsledný frontend servíruje přímo ASP.NET Core:

```bash
dotnet run --project src/PubQuiz.Server -c Release
```

Po spuštění server automaticky vygeneruje lokální TLS certifikát pro aktuální **LAN IP adresu** a vypíše do konzole **HTTPS LAN adresu** (funguje pro všechny telefony na stejné Wi-Fi i bez internetu!), stav zabezpečení moderátora (při úplně prvním startu bez nastaveného hesla vygeneruje jednorázově silné 16znakové heslo a uloží pouze jeho PBKDF2 hash) a kód hry pro `/play`:

```text
============================================================
  PubQuiz Engine spuštěn!
  Lokální / LAN adresa : https://192.168.128.71:5443
  Moderátor (/host)    : https://192.168.128.71:5443/host
  Heslo moderátora     : chráněno (PBKDF2 hash (konfigurace))
  Host 2FA (TOTP)      : neaktivní (volitelně nastavte QUIZ_HOST_TOTP_SECRET)
  Projektor (/screen)  : https://192.168.128.71:5443/screen  (párování kódem z /host nebo jednorázový odkaz)
  Hráči (/play)        : https://192.168.128.71:5443/play?join=P4X9R3
  TLS / HTTPS          : aktivní (lokální LAN certifikát)
  Lokální CA certifikát: .../state/certs/pubquiz-ca.crt
============================================================
```

> **Párování projektoru (`/screen`) bez zadávání hesla:**
> - Ve stejném prohlížeči jako přihlášený `/host` se `/screen` otevře automaticky.
> - Na cizím počítači u projektoru otevřete `/screen` (zobrazí se 6znakový párovací kód) a schvalte jej v `/host → Spárovat projektor`, nebo zkopírujte jednorázový 5minutový odkaz přímo z dashboardu moderátora.

> **HTTPS na lokální síti:**
> - Výchozí porty jsou `5443` (HTTPS) a `5080` (HTTP automaticky přesměruje na HTTPS).
> - Při prvním otevření v prohlížeči se u lokálního self-signed certifikátu zobrazí varování – stačí jej jednorázově potvrdit (*Pokročilé → Pokračovat*), případně si na notebooku moderátora/projektoru nainstalovat `state/certs/pubquiz-ca.crt` do důvěryhodných kořenových certifikátů (nebo použít vlastní certifikát přes `QUIZ_HTTPS_CERT_PATH` / `PubQuiz:Https:CertificatePath`).
> - Při spuštění v cloudu s proměnnou `PORT` (Render, Docker) aplikace automaticky poslouchá přes HTTP za cloudovou TLS reverse proxy.

### 2. Generování hashe hesla a 2FA (TOTP)
Pro produkční i lokální konfiguraci (bez ukládání čitelného hesla do souborů nebo proměnných) použijte vestavěné CLI nástroje:

```bash
# Vygeneruje PBKDF2-SHA256 hash pro QUIZ_HOST_PASSWORD_HASH (nebo PubQuiz:HostPasswordHash)
dotnet run --project src/PubQuiz.Server -- --hash-password

# Vygeneruje Base32 tajný klíč + otpauth:// URI pro Google Authenticator / Bitwarden / 1Password
dotnet run --project src/PubQuiz.Server -- --generate-totp
```

### 3. Vývojový režim (Hot Reload)
V prvním terminálu spusťte backend:
```bash
dotnet run --project src/PubQuiz.Server -p:SkipFrontendBuild=true
```
Ve druhém terminálu spusťte Vite dev server (automaticky proxuje `/api` a `/hubs`):
```bash
cd src/PubQuiz.Client && pnpm install && pnpm dev
```

### 4. Spuštění automatických testů
```bash
dotnet test PubQuiz.sln -p:SkipFrontendBuild=true
```

---

## Nasazení na cloud / free hosting (Render, Fly.io, Railway, Docker)

Aplikace automaticky čte proměnnou `PORT` a je optimalizována pro nízkou spotřebu paměti (`DOTNET_GCServer=0`).

### Konfigurační proměnné prostředí (volitelné)
| Proměnná | Popis |
| :--- | :--- |
| `QUIZ_HOST_PASSWORD_HASH` | **Doporučeno pro produkci:** PBKDF2-SHA256 hash hesla moderátora (vygenerujte příkazem `dotnet run --project src/PubQuiz.Server -- --hash-password`). |
| `QUIZ_HOST_TOTP_SECRET` | **Volitelné 2FA (TOTP):** Base32 tajný klíč pro Google Authenticator / Bitwarden / 1Password (vygenerujte příkazem `dotnet run --project src/PubQuiz.Server -- --generate-totp`). |
| `QUIZ_HOST_PASSWORD` | Přímé heslo moderátora (při startu se zahashuje v paměti). Pokud není nastaveno ani `QUIZ_HOST_PASSWORD_HASH`, vygeneruje se při 1. startu silné 16znakové heslo a do `state/runtime-secrets.json` se uloží pouze jeho PBKDF2 hash. |
| `QUIZ_ALLOW_SCREEN_PASSWORD_LOGIN` | Výchozí `false` – projektor (`/screen`) se páruje bez hesla přes párovací kód schválený z `/host` nebo jednorázový 5min odkaz. |
| `QUIZ_JWT_SECRET` | Vlastní tajný klíč pro podepisování JWT (min. 32 znaků). |
| `QUIZ_PUBLIC_URL` | Veřejná URL pro generování QR kódů (např. `https://muj-kviz.onrender.com`; jinak se detekuje automaticky z požadavku nebo LAN IP). |
| `QUIZ_DATA_DIR` | Vlastní složka obsahující podsložky `quizzes/` a `state/`. |

### Docker
```bash
docker build -t pubquiz-engine .
docker run -p 5080:5080 \
  -e QUIZ_HOST_PASSWORD_HASH='pbkdf2-sha256$...' \
  -e QUIZ_HOST_TOTP_SECRET='...' \
  pubquiz-engine
```

Na **Render.com** stačí propojit repozitář – soubor [render.yaml](render.yaml) je připravený pro okamžité nasazení ve free plánu.

---

## Tvorba vlastního kvízu a překladů

1. Vytvořte novou složku v `./quizzes/<vase-id>/` a přidejte `quiz.json` (JSON schéma pro napovídání v editoru je v [quizzes/schema/quiz.schema.json](quizzes/schema/quiz.schema.json)).
2. Lokální obrázky, audio (`.mp3`, `.wav`, `.ogg`) a videa (`.mp4`, `.webm`, `.vtt` titulky) uložte do `./quizzes/<vase-id>/media/` a odkažte je relativně (např. `"src": "media/song01.mp3"`).
3. Pro další jazykovou mutaci (např. angličtinu) stačí vytvořit soubor `./quizzes/<vase-id>/translations/en.json` (vzor v [quizzes/demo-kviz/translations/en.json](quizzes/demo-kviz/translations/en.json)).
4. **Ukázkové balíčky v repozitáři:**
   - `demo-kviz`: Rychlý 12otázkový kvíz se všemi typy otázek, lokálními médii, překladem do EN a režimem Žolíka `OnDemand`.
   - `hospodsky-kviz-01`: Kompletní 70otázkový český hospodský kvíz (5×12 základních + 10 finálových otázek) s režimem Žolíka `PreSelect`.

## Klávesové zkratky na `/host`
- `Space` nebo `→` — Další krok stavového automatu
- `P` — Pozastavit / Pokračovat aktivní otázku
- `E` — Upravit parametry aktivní otázky (čas, body, text, uznávané odpovědi)
- `Q` — Zobrazit úvodní stránku s QR kódem (při opakovaném stisku návrat zpět)
- `L` — Zobrazit průběžný žebříček (při opakovaném stisku návrat zpět)
- `B` nebo `Backspace` — Návrat zpět na předchozí obrazovku (ze žebříčku nebo QR obrazovky)
- `M` — Odeslat zprávu / předvolbu na projektor (`/screen`)
- `?` — Zobrazit nápovědu zkratek
