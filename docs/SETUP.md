# Yellow Spring SMTP Relay — Installatie en Exchange Online-configuratie

Deze handleiding beschrijft per klant de stappen om Yellow Spring SMTP Relay in gebruik te nemen:
de Entra ID app registration, de Exchange Online-kant, de installatie op de Windows-server en
twee voorbeeldconfiguraties (printer en applicatie).

> Benodigd: Global Administrator of Application Administrator (Entra ID), Exchange Administrator
> (Exchange Online), lokale beheerder op de relay-server, PowerShell-module `ExchangeOnlineManagement`.

---

## 1. App registration in Entra ID

### 1.1 Registratie aanmaken

1. Ga naar **Microsoft Entra admin center → Identity → Applications → App registrations → New registration**.
2. Naam: bijvoorbeeld `Yellow Spring SMTP Relay - <klantnaam>`.
3. Supported account types: **Accounts in this organizational directory only**.
4. Redirect URI: leeg laten.
5. Noteer na het aanmaken de **Application (client) ID** en de **Directory (tenant) ID**.

### 1.2 API-permissie `SMTP.SendAsApp`

1. Open de app registration → **API permissions → Add a permission**.
2. Tabblad **APIs my organization uses** → zoek **Office 365 Exchange Online**.
3. Kies **Application permissions** → vink **SMTP.SendAsApp** aan → **Add permissions**.
4. Klik **Grant admin consent for <tenant>** en controleer dat de status *Granted* (groen vinkje) is.

> De standaard `User.Read`-permissie (Microsoft Graph, delegated) is niet nodig en mag worden verwijderd.

### 1.3 Certificaat (voorkeur) of client secret

**Certificaat (aanbevolen).** Maak het certificaat aan op de relay-server zelf, zodat de private key de
server nooit verlaat. Voer uit in een PowerShell-venster als administrator:

```powershell
$cert = New-SelfSignedCertificate `
    -Subject "CN=Yellow Spring SMTP Relay - <klantnaam>" `
    -CertStoreLocation "Cert:\LocalMachine\My" `
    -KeyExportPolicy NonExportable `
    -KeySpec Signature -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 `
    -NotAfter (Get-Date).AddYears(2)

Export-Certificate -Cert $cert -FilePath "$env:USERPROFILE\Desktop\yellowspring-smtp-relay.cer"
$cert.Thumbprint
```

Upload `yellowspring-smtp-relay.cer` bij de app registration via **Certificates & secrets → Certificates → Upload certificate**.
Kies hetzelfde certificaat in de beheertool (tabblad **Outbound-profielen**) en klik daarna op
**Rechten private key toekennen**. De service (`NT SERVICE\YellowSpringSmtpRelay`) krijgt dan leesrecht op de private key.

> Zet een herinnering voor de vervaldatum. Een verlopen certificaat geeft bij **Test OAuth** de fout `AADSTS700027`.

**Client secret (alternatief).** Ga naar **Certificates & secrets → Client secrets → New client secret**.
Kopieer de **Value** (niet het *Secret ID*) en plak die in de beheertool. Het secret wordt met DPAPI
(LocalMachine) versleuteld opgeslagen en komt nooit in de logs.

---

## 2. Service principal registreren in Exchange Online

Exchange Online moet de app kennen als service principal. Gebruik het **Object ID van de Enterprise Application**
(*Entra ID → Enterprise applications → <app> → Overview → Object ID*). Dit is **niet** het Object ID op de
pagina *App registrations*. Een verkeerd Object ID levert later `535 5.7.3 Authentication unsuccessful` op.

```powershell
Install-Module ExchangeOnlineManagement -Scope CurrentUser   # eenmalig
Connect-ExchangeOnline -Organization <tenant>.onmicrosoft.com

$appId    = "<Application (client) ID>"
$objectId = "<Object ID van de Enterprise Application>"

New-ServicePrincipal -AppId $appId -ObjectId $objectId -DisplayName "Yellow Spring SMTP Relay"

# Controle; noteer de waarde van Identity (nodig in stap 3)
Get-ServicePrincipal | Where-Object AppId -eq $appId | Format-List DisplayName, AppId, ObjectId, Identity
```

---

## 3. Rechten op de verzendmailbox

Gebruik bij voorkeur een **gedeelde mailbox** (geen licentie nodig), bijvoorbeeld `relay@klant.nl`.

```powershell
$mailbox = "relay@klant.nl"
$sp      = "<Identity of ObjectId van de service principal uit stap 2>"

# De app mag inloggen op (namens) de verzendmailbox
Add-MailboxPermission -Identity $mailbox -User $sp -AccessRights FullAccess -AutoMapping $false

# Controle
Get-MailboxPermission -Identity $mailbox | Where-Object User -like "*Yellow Spring*"
```

### Afzenderbeleid "Behouden"

Moet een profiel de originele afzender behouden (bijvoorbeeld `facturen@klant.nl` vanuit een ERP-pakket)?
Dan heeft de service principal **SendAs** nodig op elk van die adressen. Het adres moet een mailbox, gedeelde
mailbox of groep binnen de tenant zijn:

```powershell
Add-RecipientPermission -Identity "facturen@klant.nl" -Trustee $sp -AccessRights SendAs -Confirm:$false
```

Zonder dit recht weigert Exchange Online het bericht met `554 5.2.252 SendAsDenied`. Bij het beleid
**Herschrijven** (standaard) is dit niet nodig. Dan wordt de From de verzendmailbox en komt het originele
adres in Reply-To.

---

## 4. SMTP AUTH inschakelen op de mailbox

```powershell
# Op de verzendmailbox inschakelen
Set-CASMailbox -Identity relay@klant.nl -SmtpClientAuthenticationDisabled $false

# Controle mailbox (False = ingeschakeld)
Get-CASMailbox -Identity relay@klant.nl | Format-List SmtpClientAuthenticationDisabled

# Controle tenantbreed
Get-TransportConfig | Format-List SmtpClientAuthenticationDisabled
```

* Een expliciete instelling op de mailbox (`$false`) gaat vóór de tenantinstelling. Staat de mailbox op
  *leeg* (`$null`), dan geldt de tenantinstelling.
* Controleer ook **Microsoft 365 admin center → Users → Active users → <mailbox> → Mail → Manage email apps →
  Authenticated SMTP**.
* Conditional Access-beleid voor workload identities kan de token-aanvraag blokkeren (`AADSTS53003`).

Test daarna in de beheertool op het tabblad **Outbound-profielen** met de knop **Test OAuth**. De test
controleert stap voor stap: instellingen, certificaat/secret, token, de rol `SMTP.SendAsApp` in het token en
de SMTP-login bij `smtp.office365.com:587`. De test verstuurt geen mail.

---

## 5. Installatie op de Windows-server en Windows Firewall

### 5.1 MSI installeren

```powershell
# Standaard: service als LocalService, firewallregel voor het lokale subnet
msiexec /i YellowSpringSmtpRelay-1.0.0.msi /qb

# Met een gMSA en een beperkt firewallbereik
msiexec /i YellowSpringSmtpRelay-1.0.0.msi /qb SERVICEACCOUNT="KLANT\svc-smtprelay$" FIREWALLSCOPE="192.168.10.0/24,192.168.20.15"
```

| Property | Standaard | Betekenis |
|---|---|---|
| `SERVICEACCOUNT` | `NT AUTHORITY\LocalService` | Account van de Windows-service. Voor een gMSA: `DOMEIN\naam$` (zonder wachtwoord). De waarde wordt onthouden voor upgrades. |
| `FIREWALLSCOPE` | `LocalSubnet` | Toegestane bronadressen voor de firewallregel bij de eerste installatie: `LocalSubnet` of een kommagescheiden lijst met IP-adressen/subnetten. |

De MSI installeert:

* `C:\Program Files\Yellow Spring SMTP Relay\Service` — Windows-service **Yellow Spring SMTP Relay** (`YellowSpringSmtpRelay`): automatisch
  starten (vertraagd) en herstarten na een fout.
* `C:\Program Files\Yellow Spring SMTP Relay\Beheer` — beheertool. In het Startmenu staat de snelkoppeling **Yellow Spring SMTP Relay Beheer**.
  De tool vraagt altijd om beheerdersrechten.
* `C:\ProgramData\Yellow Spring SMTP Relay` — `config.json`, `queue\`, `logs\`, `journal.jsonl`. Alleen SYSTEM, Administrators en
  de service hebben toegang; gewone gebruikers niet. Deze map blijft bij een upgrade of verwijdering staan.
* Event Log-bron **Yellow Spring SMTP Relay** (logboek *Application*) voor waarschuwingen en fouten.

> **gMSA:** het account moet op de server mogen inloggen als service (*Log on as a service*) en de gMSA moet op de
> server geïnstalleerd zijn (`Install-ADServiceAccount`, `Test-ADServiceAccount`). Kan de service niet starten, dan
> breekt de MSI de installatie af en draait die terug.

### 5.2 Firewallregels

De MSI maakt de inkomende regel **Yellow Spring SMTP Relay** aan (TCP) voor de poorten van de **actieve listeners** in de
configuratie. Het bronbereik is `FIREWALLSCOPE`. Bij een eerste installatie is dat alleen poort 25, omdat
listener 587 pas na het kiezen van een certificaat wordt ingeschakeld.

Na **Opslaan** in de beheertool wordt de regel automatisch bijgewerkt met de poorten van de actieve listeners en
het bereik onder **Instellingen → Windows Firewall**. Daar kunt u dit beheer ook uitzetten. Bij een upgrade wordt de
regel opnieuw opgebouwd uit de bestaande configuratie, zodat aanpassingen behouden blijven. Bij het verwijderen
van de software wordt de regel verwijderd.

Controle:

```powershell
Get-NetFirewallRule -DisplayName "Yellow Spring SMTP Relay" | Get-NetFirewallPortFilter
Get-NetFirewallRule -DisplayName "Yellow Spring SMTP Relay" | Get-NetFirewallAddressFilter
```

Uitgaand moet de server `login.microsoftonline.com:443` en `smtp.office365.com:587` kunnen bereiken.

### 5.3 Oude TLS-versies (alleen indien nodig)

Sommige multifunctionals ondersteunen alleen TLS 1.0 of 1.1. De minimale TLS-versie per listener staat in de
beheertool. Windows moet de oude protocollen dan wel zelf aanbieden. Recente Windows Server-versies hebben
TLS 1.0/1.1 standaard uitgeschakeld. Schakel ze alleen in als het echt niet anders kan (herstart vereist):

```powershell
foreach ($p in "TLS 1.0", "TLS 1.1") {
    $key = "HKLM:\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\$p\Server"
    New-Item -Path $key -Force | Out-Null
    New-ItemProperty -Path $key -Name Enabled -Value 1 -PropertyType DWord -Force | Out-Null
    New-ItemProperty -Path $key -Name DisabledByDefault -Value 0 -PropertyType DWord -Force | Out-Null
}
```

Beter alternatief: een aparte listener zonder TLS die alleen bereikbaar is vanaf het printer-VLAN (IP-allowlist en firewallbereik).

---

## 6. Voorbeeldconfiguraties

Configureer bij voorkeur via de beheertool. Wachtwoorden en secrets kunnen alleen daar worden ingesteld, omdat ze
als hash of DPAPI-versleuteld worden opgeslagen. Onderstaande fragmenten laten zien hoe het resultaat in
`config.json` eruitziet. Een volledige configuratie (zonder geheimen) kunt u ook met **Exporteren** en
**Importeren** naar een andere klant overzetten.

### 6.1 Printer / multifunctional: poort 25, geen TLS, IP-allowlist

Scenario: de multifunctionals op `192.168.10.0/24` versturen scan-naar-mail zonder authenticatie, met afzender
`scanner@klant.nl`.

Beheertool:

1. **Listeners**: listener *SMTP (poort 25)*, bind-IP `0.0.0.0`, poort `25`, TLS *Geen TLS*.
2. **IP-allowlist**: regel *Printers 2e verdieping*, netwerk `192.168.10.0/24`, toegestane afzenders `*@klant.nl`.
3. **Outbound-profielen**: profiel met afzenderbeleid *Herschrijven naar verzendmailbox*.
4. **Instellingen → Windows Firewall**: toegestane bronnen `192.168.10.0/24`.

```json
{
  "listeners": [
    {
      "name": "SMTP (poort 25)",
      "enabled": true,
      "bindAddress": "0.0.0.0",
      "port": 25,
      "tlsMode": "None",
      "certificateSource": "None",
      "minimumTlsVersion": "Tls12",
      "allowAuthWithoutTls": false,
      "maxConnections": 50
    }
  ],
  "ipRules": [
    {
      "name": "Printers 2e verdieping",
      "network": "192.168.10.0/24",
      "enabled": true,
      "allowedSenders": [ "*@klant.nl" ]
    }
  ],
  "outboundProfiles": [
    {
      "name": "Klant EXO",
      "tenantId": "klant.onmicrosoft.com",
      "clientId": "00000000-0000-0000-0000-000000000000",
      "authMethod": "Certificate",
      "certificateThumbprint": "<THUMBPRINT>",
      "sendingMailbox": "relay@klant.nl",
      "senderMode": "Rewrite",
      "maxMessagesPerMinute": 30
    }
  ],
  "firewall": { "manageFirewall": true, "remoteScope": "192.168.10.0/24" }
}
```

Instellingen op de printer: SMTP-server = IP van de relay-server, poort 25, geen authenticatie, geen SSL/TLS,
afzender `scanner@klant.nl`.

### 6.2 Applicatie: poort 587, STARTTLS en relay-account

Scenario: een ERP-pakket verstuurt facturen als `facturen@klant.nl` met gebruikersnaam en wachtwoord.

Beheertool:

1. **Listeners**: listener *Submission (poort 587)*, TLS *STARTTLS verplicht*, certificaatbron *Certificaatstore*.
   Kies een certificaat met de servernaam (bijvoorbeeld van de interne CA) en klik **Rechten private key toekennen**.
   Minimale TLS-versie *TLS 1.2*. *AUTH zonder TLS* uit. Zet de listener op **Actief**.
2. **Relay-accounts**: account `erp-facturen`, **Wachtwoord instellen…**, toegestane afzenders `facturen@klant.nl`.
3. **Outbound-profielen**: met beleid *Behouden* moet de service principal SendAs hebben op `facturen@klant.nl`
   (zie stap 3). Met *Herschrijven* is dat niet nodig.

```json
{
  "listeners": [
    {
      "name": "Submission (poort 587)",
      "enabled": true,
      "bindAddress": "0.0.0.0",
      "port": 587,
      "tlsMode": "StartTlsRequired",
      "certificateSource": "Store",
      "certificateThumbprint": "<THUMBPRINT VAN HET SERVERCERTIFICAAT>",
      "minimumTlsVersion": "Tls12",
      "allowAuthWithoutTls": false,
      "maxConnections": 20
    }
  ],
  "accounts": [
    {
      "username": "erp-facturen",
      "passwordHash": "pbkdf2-sha256$210000$…$…",
      "enabled": true,
      "description": "ERP-server facturatie",
      "allowedSenders": [ "facturen@klant.nl" ]
    }
  ]
}
```

Instellingen in de applicatie: server = FQDN van de relay-server (moet overeenkomen met het certificaat), poort 587,
STARTTLS, gebruikersnaam `erp-facturen` met het ingestelde wachtwoord.

### 6.3 Controleren

1. **Status → Testmail versturen…**: verstuurt een bericht via listener → queue → Exchange Online en toont het resultaat.
   Zonder relay-account moet `127.0.0.1` in de IP-allowlist staan.
2. **Status → Laatste 100 berichten** en **Logs** (`messages-*.log`): per bericht bron-IP, account/regel,
   MAIL FROM, RCPT TO, grootte, profiel, resultaat en responscode van Exchange Online.
