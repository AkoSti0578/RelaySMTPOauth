# Yellow Spring SMTP Relay

Lichtgewicht SMTP-relay voor Windows Server. Applicaties en multifunctionals versturen mail zoals ze gewend zijn:
met SMTP AUTH (Basic Auth: AUTH LOGIN/PLAIN) of anoniem vanaf een toegestaan IP-adres. De relay stuurt de mail
via **SMTP AUTH met XOAUTH2** door naar **Exchange Online**, op basis van een Entra ID app registration
(client credentials flow) en een (gedeelde) verzendmailbox. Zo blijven apparaten werken nu Microsoft Basic Auth
voor SMTP AUTH uitschakelt.

* Installatie en Exchange Online-configuratie: **[docs/SETUP.md](docs/SETUP.md)**
* Bouwen: zie [Bouwen](#bouwen)

## Architectuur

```
 Printers / apps                       Windows-server (klantnetwerk)                               Microsoft 365
┌──────────────┐ SMTP :25 (IP-allowlist)┌──────────────────────────────────────────────────────┐
│ MFP / printer├────────────────────────►│ YellowSpringSmtpRelay.Service (Windows-service)      │
└──────────────┘                         │                                                      │
┌──────────────┐ SMTP :587 STARTTLS      │  Inbound (SmtpServer)        Queue (ProgramData)     │  SMTP 587 STARTTLS
│ Applicatie   ├────────────────────────►│  • listeners / TLS     ──►   pending\ id.eml+json    │  AUTH XOAUTH2
└──────────────┘ AUTH LOGIN / PLAIN      │  • AUTH + lockout             failed\                │ ┌──────────────────┐
                                         │  • IP-allowlist (CIDR)              │                ├►│smtp.office365.com│
                                         │  • afzenderbeleid                   ▼                │ └──────────────────┘
                                         │  • 250 pas na fsync     Delivery worker (MailKit)    │ ┌──────────────────┐
                                         │                         • retry + backoff            ├►│ Entra ID (MSAL)  │
                                         │                         • throttle per mailbox       │ │ client creds     │
                                         │                         • failover-profiel, NDR      │ └──────────────────┘
                                         │  Named pipe (alleen Administrators)                  │
                                         └──────────────────────────▲───────────────────────────┘
                                                                    │ status, queue, Test OAuth, reload
                                         ┌──────────────────────────┴───────────────────────┐
                                         │ YellowSpringSmtpRelay.Admin (WPF, als beheerder) │── leest/schrijft config.json
                                         └──────────────────────────────────────────────────┘
```

### Berichtstroom

1. **Verbinding.** Een geblokkeerd IP (te veel mislukte AUTH-pogingen) of een verbinding boven het maximum per listener
   krijgt direct `421`.
2. **AUTH** (optioneel). PBKDF2-SHA256-hash, 210.000 iteraties. Na *X* mislukte pogingen binnen *Y* minuten wordt het
   IP *Z* minuten geblokkeerd. AUTH zonder TLS kan alleen als dat per listener is aangezet (`538 5.7.11` anders).
3. **MAIL FROM.** Een STARTTLS-verplichte listener zonder TLS geeft `530 5.7.0`. Daarna wordt de identiteit bepaald:
   het relay-account of de meest specifieke IP-regel. Geen van beide: `530 5.7.0 Authentication required`. Een te groot
   bericht (SIZE) geeft `552 5.3.4`. Een niet-toegestane afzender geeft `550 5.7.1`.
4. **DATA.** De From-header moet ook binnen de toegestane afzenders vallen (`550 5.7.1`). Het bericht wordt als `.eml` +
   `.json` naar `%ProgramData%\Yellow Spring SMTP Relay\queue\pending` geschreven (write-through + flush, daarna een atomaire rename).
   Pas dan volgt `250 2.0.0 Ok: queued as <id>`. Lukt opslaan niet, dan volgt `451 4.3.0` en probeert de client het later opnieuw.
5. **Aflevering.** Per profiel wordt het afzenderbeleid toegepast:
   * **Herschrijven**: From wordt `"Originele naam" <verzendmailbox>`, Reply-To het originele adres en MAIL FROM de verzendmailbox.
   * **Behouden**: From blijft origineel en MAIL FROM wordt het From-adres. Dit vereist SendAs.

   `Sender`, `DKIM-Signature` en `Return-Path` worden verwijderd. MSAL levert het token (in-memory cache, automatisch
   vernieuwd). Daarna verbindt MailKit met `smtp.office365.com:587` (STARTTLS) en logt in met XOAUTH2. Een throttle per
   mailbox houdt maximaal *N* berichten per minuut aan (standaard 30, de limiet van Exchange Online).
6. **Resultaat.**
   * Geslaagd: het bericht verdwijnt uit de queue.
   * Tijdelijke fout (4xx, netwerk, token, authenticatie): een nieuwe poging volgens het schema 1, 5, 15, 60, 60 … minuten, tot maximaal 24 uur.
     Een failover-profiel wordt direct geprobeerd.
   * Permanente fout (5xx) of verlopen: het bericht gaat naar `queue\failed` en eventueel volgt een NDR naar de afzender.
   * Geweigerde ontvangers: de overige ontvangers krijgen het bericht. Voor permanent geweigerde ontvangers volgt een NDR,
     tijdelijk geweigerde ontvangers krijgen een nieuwe poging.

De queue overleeft een herstart. Bij het opstarten worden onvolledige schrijfacties (berichten zonder `250`) opgeruimd
en halverwege verplaatste berichten hersteld.

### Configuratie en beveiliging

| Onderwerp | Implementatie |
|---|---|
| Configuratie | `%ProgramData%\Yellow Spring SMTP Relay\config.json` (atomair opgeslagen). De service herlaadt bij een wijziging (bestandsbewaking + reload via de pipe). Listeners herstarten alleen als hun eigen instellingen wijzigen; accounts, IP-regels en profielen gelden direct. |
| Geheimen | Client secrets en PFX-wachtwoorden versleuteld met DPAPI (LocalMachine + entropy). Wachtwoorden van relay-accounts alleen als PBKDF2-hash. Nooit in logs of export. |
| Toegang | De ProgramData-map heeft geen overerving; alleen SYSTEM, Administrators en `NT SERVICE\YellowSpringSmtpRelay` hebben toegang. De named pipe is alleen voor Administrators/SYSTEM/de service, netwerktoegang is geweigerd. De beheertool vereist beheerdersrechten. |
| Service-account | `LocalService` (standaard) of een gMSA. Bestands-ACL's en private-key-rechten gaan via de service-SID `NT SERVICE\YellowSpringSmtpRelay`, dus onafhankelijk van het account. |
| Export/import | **Exporteren** schrijft de configuratie zonder geheimen, voor uitrol bij een volgende klant. **Importeren** behoudt geheimen van items met hetzelfde ID. |
| Logging | Serilog: `logs\relay-JJJJMMDD.log` (algemeen) en `logs\messages-JJJJMMDD.log` (één regel per bericht: tijd, bron-IP, account/regel, MAIL FROM, RCPT TO, grootte, profiel, resultaat, responscode, zonder inhoud). Waarschuwingen en fouten ook in de Event Log (bron *Yellow Spring SMTP Relay*). Retentie standaard 30 dagen. |

## Solution-structuur

| Project | Doel |
|---|---|
| `src/Relay.Core` | Platformonafhankelijke kern: configuratie, beveiliging (PBKDF2, DPAPI, CIDR, lockout), afzenderbeleid, persistente queue, inbound (SmtpServer), outbound (MSAL + MailKit XOAUTH2, throttle, foutclassificatie, NDR, Test OAuth), delivery worker en named-pipe-protocol. |
| `src/Relay.Service` | Windows-service (Worker Service + `UseWindowsService`), Serilog, named-pipe-server. Bevat ook de MSI-acties `--configure-firewall` en `--remove-firewall`. |
| `src/Relay.Admin` | WPF-beheertool (Nederlandstalig, `requireAdministrator`) met de tabbladen Status, Listeners, Relay-accounts, IP-allowlist, Outbound-profielen, Queue, Logs en Instellingen. |
| `installer/Relay.Installer` | WiX v5 MSI: service, beheertool, Startmenu-snelkoppeling, ProgramData-ACL's, Event Log-bron, firewallregel, vaste UpgradeCode. |
| `tests/Relay.Tests` | xUnit: unit tests (auth, CIDR, afzenderbeleid, retry/queue, throttle, foutclassificatie, configuratie) en integratietests met een fake Exchange-SMTP-server met XOAUTH2. |

## Bouwen

Vereisten: .NET 8 SDK. Voor de MSI is Windows nodig (WiX Toolset v5 komt via NuGet mee).

```powershell
.\build.ps1 -Version 1.0.0            # restore, build, tests, MSI → .\out\YellowSpringSmtpRelay-1.0.0.msi
```

Losse stappen:

```powershell
dotnet build YellowSpringSmtpRelay.sln
dotnet test tests\Relay.Tests
dotnet build installer\Relay.Installer -c Release -p:ProductVersion=1.0.0
```

De service kan voor ontwikkeling ook als console-app draaien. Met de omgevingsvariabele `YS_SMTP_RELAY_ROOT`
gebruikt hij een andere datamap dan `%ProgramData%\Yellow Spring SMTP Relay`.

## Troubleshooting

Gebruik eerst **Test OAuth** (tabblad Outbound-profielen). Die test meldt bij welke stap het misgaat. Daarna kunt u
**Testmail versturen** (tabblad Status) gebruiken om de hele keten te testen.

### Exchange Online / Entra ID

| Code / melding | Betekenis | Oplossing |
|---|---|---|
| `535 5.7.3 Authentication unsuccessful` | Exchange Online accepteert het token niet voor deze mailbox. | Controleer: service principal geregistreerd met `New-ServicePrincipal` met het **Object ID van de Enterprise Application** (niet van de App registration); `FullAccess` van de service principal op de verzendmailbox; juiste verzendmailbox (UPN); `SMTP.SendAsApp` met admin consent. Na het toekennen van rechten kan het tot ongeveer 30 minuten duren voordat ze actief zijn. |
| `535 5.7.139 Authentication unsuccessful, SmtpClientAuthentication is disabled …` | SMTP AUTH staat uit voor de mailbox of de tenant. | `Set-CASMailbox <mailbox> -SmtpClientAuthenticationDisabled $false`; controleer `Get-TransportConfig`. |
| `554 5.2.252 SendAsDenied; … not allowed to send as …` | Het From-adres is niet de verzendmailbox en er is geen SendAs-recht (beleid *Behouden*). | `Add-RecipientPermission <adres> -Trustee <service principal> -AccessRights SendAs`, of zet het profiel op **Herschrijven**. Het adres moet binnen de tenant bestaan. Bij deze fout wordt een failover-profiel geprobeerd. |
| `5.7.60 SMTP; Client does not have permissions to send as this sender` | Zelfde oorzaak als SendAsDenied. | Zie hierboven. |
| `530 5.7.57 Client not authenticated to send mail` | Sessie niet geauthenticeerd. | Bekijk de OAuth-configuratie met Test OAuth. |
| `432 4.3.2 STOREDRV.ClientSubmit; sender thread limit exceeded` | Te veel gelijktijdige verbindingen of berichten voor de mailbox. | Tijdelijk: de relay probeert het automatisch opnieuw. Verlaag eventueel *Parallelle afleveringen* of *Max. berichten per minuut*. |
| `5.2.0 … SubmissionQuotaExceededException` | Dagelijkse verzendlimiet van de mailbox bereikt. | Wachten of de mail over meerdere verzendmailboxen/profielen verdelen. |
| `5.7.708` / `5.7.750` | Tenant (tijdelijk) geblokkeerd voor uitgaande mail. | Controleer het Microsoft 365 Defender-portal (*Restricted entities*) en de servicestatus. |
| Token: *rol SMTP.SendAsApp ontbreekt* (Test OAuth) | Permissie ontbreekt of geen admin consent. | Stap 1.2 van SETUP.md. |
| `AADSTS7000215` | Ongeldig client secret. | Gebruik de secret-**Value**, niet het Secret ID. |
| `AADSTS7000222` | Client secret verlopen. | Nieuw secret aanmaken en invoeren. |
| `AADSTS700027` / `AADSTS700024` | Certificaat niet (meer) geüpload of verlopen. | Upload de `.cer` opnieuw of vervang het certificaat. |
| `AADSTS700016` | Application (client) ID onbekend in deze tenant. | Controleer Client ID en Tenant ID. |
| `AADSTS90002` | Tenant niet gevonden. | Controleer de Tenant ID. |
| `AADSTS53003` | Geblokkeerd door Conditional Access. | Sluit de workload identity uit of pas het beleid aan. |
| Certificaat: *private key niet bruikbaar* / `CryptographicException` | Het service-account kan de private key niet lezen. | Beheertool: **Rechten private key toekennen**. |

### Inbound (antwoorden van de relay aan apparaten)

| Antwoord | Oorzaak |
|---|---|
| `530 5.7.0 Authentication required` | Bron-IP staat niet in de IP-allowlist en er is niet ingelogd. |
| `530 5.7.0 Must issue a STARTTLS command first` | Listener vereist STARTTLS. |
| `538 5.7.11 Encryption required …` | AUTH zonder TLS terwijl dat op de listener niet is toegestaan. |
| `535 authentication failed` | Onjuiste gebruikersnaam of wachtwoord (telt mee voor de lockout). |
| `421 4.7.0 Too many failed authentication attempts` | IP tijdelijk geblokkeerd. Deblokkeren kan op het tabblad Status. |
| `421 4.3.2 Too many connections` | Maximum aantal gelijktijdige verbindingen van de listener bereikt. |
| `550 5.7.1 Sender address … is not allowed` | MAIL FROM of From-header valt buiten de toegestane afzenders. |
| `552 5.3.4 Message size exceeds …` | Bericht groter dan de ingestelde maximale grootte (standaard 35 MB). |
| `451 4.3.0 Temporary storage failure` | De queue kon niet naar schijf schrijven (schijf vol, rechten). Zie het logbestand. |
| TLS-handshake mislukt (in log) | Het apparaat ondersteunt de minimale TLS-versie niet, of het certificaat is ongeldig. Zie SETUP.md §5.3. |

### Overige controles

* **De service start niet:** bekijk de Event Log (*Application*, bron *Yellow Spring SMTP Relay*) en `logs\relay-*.log`.
  Een bezette poort (bijvoorbeeld IIS SMTP of een andere relay op poort 25) staat als fout bij de listener op het tabblad Status.
* **Berichten blijven in de wachtrij:** tabblad Queue toont per bericht de laatste fout en de volgende poging.
  Met **Opnieuw proberen** gaat een bericht direct terug in de wachtrij.
* **Configuratie wordt niet geladen:** een ongeldige `config.json` wordt geweigerd en de vorige configuratie blijft
  actief. De melding staat op het tabblad Status.
