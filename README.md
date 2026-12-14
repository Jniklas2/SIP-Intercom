# SIP-Intercom

Ein kleines Windows-Programm für SIP-Türsprechstellen (gedacht für Behnke P2 SIP an einer FreePBX):

- meldet sich als Nebenstelle an der FreePBX an
- nimmt Anrufe von einer oder mehreren Sprechstellen entgegen
- zeigt das Video der Sprechstelle an (H.264 oder VP8)
- minimale Oberfläche:
  - **Beim Klingeln:** Name der Sprechstelle, Buttons **Annehmen** und **Ablehnen**
  - **Im Gespräch:** Name, Videobild, Buttons **Stumm** (an/aus), **Auflegen** und **Tür öffnen** (sendet DTMF `0#`)

Der Name der Sprechstelle kommt von der FreePBX per SIP. Angezeigt wird der CallerID-Name, den du in FreePBX bei der
Sprechstelle einträgst. Gibt es keinen Namen, wird die Rufnummer angezeigt.

## Installation

1. Unter [Releases](../../releases) die neueste `SipIntercom-<version>-win-x64.zip` herunterladen und entpacken,
   z. B. nach `C:\Programme\SipIntercom` oder `C:\Tools\SipIntercom`.
2. `appsettings.json` im selben Ordner mit einem Texteditor öffnen und ausfüllen (siehe unten).
3. `SipIntercom.exe` starten. Wenn die Anmeldung klappt, wird der Punkt im Fenster grün.
   Beim ersten Start fragt Windows evtl. nach der Firewall: Zugriff im **privaten** Netzwerk erlauben.
   Sonst kommen keine Anrufe und kein Ton/Video an.

Für den Autostart eine Verknüpfung zu `SipIntercom.exe` in `shell:startup` ablegen.

> **Update:** Beim Entpacken einer neuen Version wird `appsettings.json` überschrieben. Vorher sichern
> und danach zurückkopieren. Alternativ kann der Pfad zur Konfiguration als Parameter übergeben werden:
> `SipIntercom.exe D:\Konfig\intercom.json`

Es wird nichts weiter benötigt: .NET und FFmpeg (für das Video) sind im ZIP enthalten.

## Konfiguration (`appsettings.json`)

```jsonc
{
  "Sip": {
    "Server": "192.168.1.10",      // IP oder Hostname der FreePBX
    "Port": 5060,                  // SIP-Port der FreePBX
    "Transport": "udp",            // "udp" oder "tcp"
    "Username": "620",             // Extension dieses Programms
    "AuthUsername": "",            // nur nötig, wenn abweichend von der Extension
    "Password": "geheim",          // Secret der Extension
    "LocalPort": 5060,             // lokaler SIP-Port, 0 = beliebig
    "RegisterExpirySeconds": 300,
    "KeepAliveSeconds": 25         // UDP-Keep-Alive an die FreePBX, 0 = aus
  },
  "DoorStations": [],              // optional: [ { "SipUser": "621", "Name": "Haustür" } ]
  "Door": {
    "DtmfCode": "0#",              // DTMF-Folge zum Türöffnen
    "DtmfMode": "rfc2833",         // "rfc2833" oder "info"
    "ToneDurationMs": 160,
    "TonePauseMs": 120
  },
  "Audio": {
    "InputDevice": "",             // Teil des Mikrofon-Namens, leer = Windows-Standard
    "OutputDevice": ""             // Teil des Lautsprecher-Namens, leer = Windows-Standard
  },
  "Ui": {
    "RingtoneFile": "",            // eigener Klingelton (WAV), leer = eingebauter Gong
    "TopmostDuringCall": true,     // Fenster beim Klingeln/Gespräch im Vordergrund halten
    "StartMinimized": false
  }
}
```

`DoorStations` brauchst du normalerweise nicht. Damit überschreibst du nur den Namen, den die FreePBX schickt,
für eine bestimmte Nummer.

## FreePBX einrichten

1. **Extension für das Programm** (z. B. `620`), Typ *PJSIP*:
   - *Advanced → Disallowed/Allowed Codecs:* `alaw`, `ulaw`, `g722` und **`h264`** (oder `vp8`) erlauben
   - Video erlauben: In *Settings → Asterisk SIP Settings → General* bei *Video Support* **Enabled**
     wählen und unter *Codecs* `h264` aktivieren. Ohne diese Einstellung entfernt Asterisk das Video.
   - *DTMF Signaling:* `RFC 4733` (Standard). Wenn die Tür mit `rfc2833` nicht öffnet, hier `SIP-INFO`
     einstellen und im Programm `"DtmfMode": "info"` setzen.
   - *Direct Media:* `No` ist am robustesten (Medien laufen über die FreePBX).
2. **Extension je Sprechstelle** (z. B. `621`, `622`):
   - *Display Name / CallerID* = Name, der im Programm erscheinen soll, z. B. `Haustür`
   - gleiche Codec-Einstellungen wie oben (inkl. `h264`)
3. Optional *Send Connected Line* / *Trust RPID* aktivieren. Das Programm liest den Namen aus
   `P-Asserted-Identity`, dann `Remote-Party-ID`, dann `From`.

## Behnke P2 SIP einrichten

Im Webinterface der Sprechstelle:

1. **SIP-Konto:** Registrar/Proxy = IP der FreePBX, Benutzer/Passwort = Extension der Sprechstelle (z. B. `621`).
2. **Ruftaste / Zielrufnummer:** Extension des Programms (z. B. `620`). Für mehrere Empfänger eine
   Ringgruppe in FreePBX anlegen und deren Nummer eintragen.
3. **Video:** Videoübertragung per SIP aktivieren, Codec **H.264**.
4. **Türöffner / Relais:** per DTMF schalten, Code **`0#`** (muss mit `Door.DtmfCode` übereinstimmen).
   DTMF-Modus passend zu FreePBX: RFC 2833/4733 bzw. SIP INFO.

## Bedienung

| Zustand    | Anzeige / Aktion |
|------------|------------------|
| Bereit     | Anmeldestatus (grün = angemeldet), letzter Anruf |
| Klingelt   | Gong, Fenster kommt nach vorne. **Annehmen** / **Ablehnen** |
| Gespräch   | Video, **Stumm** (Mikrofon aus/an), **Auflegen**, **Tür öffnen** |

Es wird immer ein Gespräch gleichzeitig geführt. Ruft eine zweite Sprechstelle an, während es bereits klingelt
oder ein Gespräch läuft, bekommt sie „besetzt“.

## Fehlersuche

Logdateien: `%LOCALAPPDATA%\SipIntercom\logs\sipintercom-<datum>.log`

- **Punkt bleibt rot:** Server, Port, Extension und Passwort prüfen. Ist der lokale Port belegt (z. B. durch
  ein anderes Softphone), `LocalPort` auf `0` oder einen anderen Port setzen.
- **Klingelt nicht:** Windows-Firewall für `SipIntercom.exe` erlauben.
- **Klingelt nach einigen Minuten Leerlauf nicht mehr:** Eine Firewall/NAT vergisst die UDP-Verbindung zur FreePBX.
  Dagegen sendet das Programm alle `KeepAliveSeconds` (Standard 25 s) ein Keep-Alive. Hilft das nicht, den Wert
  verkleinern (z. B. 15) oder `RegisterExpirySeconds` auf 60–120 senken.
- **Ton geht, aber kein Video (im Log „no video RTP packets received“):** Meist blockiert die Windows-Firewall
  eingehendes UDP. Ton kommt trotzdem an, weil das Programm selbst Ton sendet. In
  *Windows-Sicherheit → Firewall → Zugriff von App durch die Firewall zulassen* `SipIntercom.exe` für das
  verwendete Netzwerkprofil (Domäne/Privat/Öffentlich) freigeben. Nach einem Update in einen neuen Ordner
  gilt die alte Freigabe nicht mehr.
- **Kein Video:** Video in FreePBX aktivieren und `h264` bei allen beteiligten Extensions erlauben (siehe oben).
  Kommt nach einigen Sekunden kein Bild, zeigt das Fenster den Grund an (kein Video angeboten, keine
  Videopakete, Video nicht dekodierbar). Das Programm fordert bis dahin selbst neue Schlüsselbilder an
  (RTCP PLI/FIR und SIP INFO `picture_fast_update`). In der Logdatei steht, welche Medien ausgehandelt wurden.

### Diagnose-Log

Für die Fehlersuche lässt sich in `appsettings.json` ein ausführliches Log einschalten (danach das Programm neu starten):

```jsonc
"Logging": {
  "Verbose": true,      // SDP, Codecs, RTP-Adressen, Schlüsselbild-Anforderungen, Video-Statistik alle 5 s
  "SipMessages": true   // alle SIP-Nachrichten vollständig
}
```

Beides ist standardmäßig aus, weil die Logdatei sonst schnell wächst. Nach der Fehlersuche wieder auf `false` stellen.
- **Tür öffnet nicht:** `DtmfMode` zwischen `rfc2833` und `info` umstellen. Den DTMF-Modus in FreePBX und
  in der Sprechstelle gleich einstellen.

## Entwicklung

Voraussetzung: .NET 10 SDK.

```bash
dotnet build SipIntercom.sln
```

```bash
dotnet test SipIntercom.sln
```

Projektaufbau:

- `src/SipIntercom.Core` – SIP-Logik ohne Oberfläche (Registrierung, Anruf, DTMF, Namensermittlung); läuft auch unter Linux
- `src/SipIntercom.App` – WPF-Oberfläche, Windows-Audio, FFmpeg-Videodekodierung
- `tests/SipIntercom.Core.Tests` – Unit-Tests und Ende-zu-Ende-Tests über Loopback (simulierte Sprechstelle)

Die App lädt FFmpeg aus dem Unterordner `ffmpeg` neben der exe (FFmpeg 8.1, shared). Für lokale Tests unter Windows
die DLLs aus einem [BtbN-Build](https://github.com/BtbN/FFmpeg-Builds/releases) (`win64-lgpl-shared-8.1`) dorthin
kopieren oder FFmpeg in den `PATH` legen.

### Release erstellen

Ein Release wird von GitHub Actions automatisch gebaut und veröffentlicht:

```bash
git tag v1.0.0
```

```bash
git push origin v1.0.0
```

Alternativ: *Actions → Release → Run workflow* und die Version eingeben. Der Workflow testet, baut eine eigenständige
`SipIntercom.exe`, legt FFmpeg, `appsettings.json` und diese README dazu und hängt das ZIP an das GitHub-Release.

## Lizenzen

Verwendet [SIPSorcery](https://github.com/sipsorcery-org/sipsorcery) (BSD-3-Clause) und
[FFmpeg](https://ffmpeg.org) (LGPL, im Release unter `ffmpeg/LICENSE.txt`).
