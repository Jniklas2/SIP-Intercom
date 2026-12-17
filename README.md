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

1. Unter [Releases](../../releases) die neueste `SipIntercom.exe` herunterladen. Es ist nur diese eine Datei:
   .NET und FFmpeg (für das Video) sind eingebettet.
2. `SipIntercom.exe` starten, egal von wo (z. B. aus *Downloads* oder einer Netzwerkfreigabe). Das Programm kopiert sich
   beim ersten Start nach `%LOCALAPPDATA%\Programs\SipIntercom`, legt auf dem Desktop und im Startmenü die Verknüpfung *SIP-Intercom*
   an und läuft ab dann von dort; die heruntergeladene Datei kann danach gelöscht werden. Wer das nicht möchte, startet mit `SipIntercom.exe --portable`. Beim ersten Start erscheint die **Einrichtung**: SIP-Server, Benutzer (Extension),
   Passwort, optional Namen der Sprechstellen und der Türcode. Nach dem Speichern meldet sich das Programm an.
   Wenn die Anmeldung klappt, wird der Punkt im Fenster und am Symbol im Infobereich grün.
   Beim ersten Start fragt Windows evtl. nach der Firewall: Zugriff im **privaten** Netzwerk erlauben.
   Sonst kommen keine Anrufe und kein Ton/Video an.

**Autostart:** In der Einrichtung ist „Mit Windows starten“ vorausgewählt (Eintrag unter
`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, abschaltbar über *Einstellungen …*). Mit
„Beim Start nur im Infobereich“ startet das Programm unsichtbar im Infobereich und zeigt das Fenster erst,
wenn es klingelt. Der Autostart zeigt immer auf die exe, die zuletzt gestartet wurde.

### Updates

**Von Hand:** Die neue `SipIntercom.exe` herunterladen und starten. Ist sie eine andere Datei und nicht älter als die
installierte (aus dem Update-Ordner gestartet: auch wenn älter), ersetzt sie diese und beendet die laufende Version (nicht während eines Gesprächs). Die Einstellungen bleiben erhalten,
weil sie nicht neben der exe liegen.

**Automatisch im internen Netz:** Zu jedem Release gehört neben `SipIntercom.exe` eine `version.json`
(Version und SHA-256-Prüfsumme). Beide Dateien in einen Update-Ordner legen, entweder

- eine Netzwerkfreigabe, z. B. `\\server\freigabe\SipIntercom` (Leserecht für die Benutzer genügt), oder
- einen internen Webserver, z. B. `http://intranet/sipintercom/` (IIS, nginx, NAS …; Windows-Anmeldung wird mitgeschickt).

Diesen Ort in der Einrichtung unter *Updates* (bzw. `Update.Source` in der `appsettings.json`) eintragen
oder zentral als [Vorgabe des Administrators](#vorgaben-des-administrators) festlegen. Am einfachsten: Die
Benutzer starten die exe beim ersten Mal direkt aus dem Update-Ordner. Liegt dort eine `version.json`, wird dieser
Ordner automatisch als Update-Quelle übernommen, sofern noch keine eingetragen ist (ein Netzlaufwerk wie `Z:\` wird
dabei als `\\server\freigabe\…` gespeichert). Das Programm
schaut eine Minute nach dem Start und danach alle `Update.CheckIntervalHours` Stunden nach. Findet es eine neuere
Version, lädt es sie, prüft die Prüfsumme und startet neu, sobald weder ein Anruf klingelt noch ein Gespräch läuft.
Danach kommt kurz der Hinweis „Aktualisiert auf Version …“. Von Hand: Rechtsklick auf das Symbol → *Nach Updates suchen*, oder derselbe Knopf unten in den Einstellungen. Wann zuletzt geprüft wurde und wann die nächste Prüfung ansteht, steht neben dem Knopf und im Menü am Symbol (dort nur, wenn die Einstellungen nicht ausgeblendet sind).
Maßgeblich ist, was im Update-Ordner liegt: Weicht die Prüfsumme in der `version.json` von der laufenden exe ab,
wird aktualisiert, auch bei gleicher oder älterer Versionsnummer. Zum Zurückgehen also einfach die ältere exe samt
ihrer `version.json` in den Ordner legen. Erst die exe kopieren, dann die `version.json`.

### Infobereich (Tray)

Das **X** schließt das Fenster nicht, sondern legt das Programm in den Infobereich neben der Uhr. Es bleibt angemeldet
und das Fenster kommt beim Klingeln wieder nach vorne. Nach dem Auflegen geht es wieder dorthin zurück, wo es
vorher war (Infobereich bzw. minimiert). Läuft gerade ein Gespräch oder klingelt es, wird es mit dem X
wie bisher beendet bzw. abgelehnt.

Am Symbol im Infobereich (der Punkt zeigt den Anmeldestatus: grün angemeldet, gelb Anmeldung läuft, rot Fehler, orange angemeldet mit „Nicht stören“):

- **Linksklick:** Fenster öffnen
- **Rechtsklick:** Öffnen, Einstellungen … (falls nicht vom Administrator ausgeblendet), Konfigurationsordner öffnen, Logordner öffnen, Nach Updates suchen, **Beenden**

Ein zweiter Start von `SipIntercom.exe` holt nur das Fenster des laufenden Programms nach vorne.

## Konfiguration (`appsettings.json`)

Die Einstellungen liegen pro Windows-Benutzer unter `%APPDATA%\SipIntercom\appsettings.json`
(Rechtsklick auf das Symbol im Infobereich → *Konfigurationsordner öffnen*). Die wichtigsten Werte lassen sich über
*Einstellungen …* ändern, alle anderen direkt in der Datei (danach das Programm neu starten).
Fehlt die Datei oder enthält sie noch die Beispielwerte, erscheint beim Start die Einrichtung.
Eine `appsettings.json` aus einer älteren Version neben der exe wird beim ersten Start automatisch dorthin übernommen.

Alternativ kann der Pfad zu einer Konfigurationsdatei als Parameter übergeben werden:
`SipIntercom.exe D:\Konfig\intercom.json`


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
    "StartMinimized": false        // true = beim Start nur im Infobereich, Fenster erst beim Klingeln
  },
  "Logging": {
    "Verbose": false,
    "SipMessages": false
  },
  "Update": {
    "Source": "",                  // Update-Ordner oder http(s)-Adresse, leer = keine automatischen Updates
    "CheckIntervalHours": 4        // Stunden zwischen zwei Prüfungen, 0 = nur nach dem Start
  }
}
```

`DoorStations` brauchst du normalerweise nicht. Damit überschreibst du nur den Namen, den die FreePBX schickt,
für eine bestimmte Nummer.

## Vorgaben des Administrators

Ein Administrator kann Einstellungen für alle Benutzer eines PCs **festlegen** (`Enforced`, nicht änderbar)
oder **vorbelegen** (`Defaults`, nur Startwert für die Einrichtung, danach änderbar). Festgelegte Felder sind in
der Einrichtung bzw. unter *Einstellungen …* ausgegraut. Sind alle nötigen Werte (Server, Benutzer, Passwort)
festgelegt, startet das Programm ohne Einrichtung. Festgelegte Werte werden nicht in die `appsettings.json` des
Benutzers geschrieben. Wird eine Vorgabe aufgehoben, gilt wieder der eigene Wert des Benutzers.

Es gibt drei Quellen. Spätere gewinnen bei gleichen Feldern:

1. Datei `%ProgramData%\SipIntercom\policy.json`
2. Registry `HKCU\Software\Policies\SipIntercom` (Benutzer-GPO)
3. Registry `HKLM\Software\Policies\SipIntercom` (Computer-GPO)

**policy.json** hat in `Enforced` und `Defaults` denselben Aufbau wie `appsettings.json`. Es gelten nur die Felder,
die drinstehen. Zusätzlich gibt es `Autostart` (Mit Windows starten) und `AllowSettings`
(`false` blendet *Einstellungen …* im Infobereich aus):

```jsonc
{
  "Enforced": {
    "Sip": { "Server": "pbx.firma.local", "Port": 5060, "Transport": "udp" },
    "DoorStations": [ { "SipUser": "621", "Name": "Haustür" } ],
    "Door": { "DtmfCode": "0#", "DtmfMode": "rfc2833" },
    "Update": { "Source": "\\\\server\\freigabe\\SipIntercom" },
    "Autostart": true
  },
  "Defaults": {
    "Ui": { "StartMinimized": true }
  },
  "AllowSettings": true
}
```

**Registry (z. B. per GPO-Registrierungseinstellung):** unter dem Schlüssel `Enforced` bzw. `Defaults` ein
Unterschlüssel je Abschnitt (`Sip`, `Door`, `Audio`, `Ui`, `Logging`, `Update`), die Werte heißen wie in der JSON-Datei:

| Wert | Typ | Beispiel |
|------|-----|----------|
| Text (`Server`, `Username`, `DtmfCode`, `Transport`, `DtmfMode` …) | REG_SZ | `HKLM\…\SipIntercom\Enforced\Sip` → `Server` = `pbx.firma.local` |
| Zahl (`Port`, `LocalPort` …) | REG_DWORD | `…\Enforced\Sip` → `Port` = `5060` |
| Ja/Nein (`StartMinimized`, `Autostart` …) | REG_DWORD 1/0 | `…\Enforced` → `Autostart` = `1` |
| `DoorStations` | REG_MULTI_SZ, eine Zeile `SipUser=Name` je Sprechstelle | `…\Enforced` → `DoorStations` = `621=Haustür` |
| `AllowSettings` | REG_DWORD 1/0, direkt unter `SipIntercom` | `0` = *Einstellungen …* ausblenden |

```bat
reg add "HKLM\Software\Policies\SipIntercom\Enforced\Sip" /v Server /t REG_SZ /d pbx.firma.local /f
reg add "HKLM\Software\Policies\SipIntercom\Enforced" /v DoorStations /t REG_MULTI_SZ /d "621=Haustür\0622=Garage" /f
reg add "HKLM\Software\Policies\SipIntercom" /v AllowSettings /t REG_DWORD /d 0 /f
```

Ist eine Vorgabe fehlerhaft (z. B. Text bei `Port`), startet das Programm nicht und nennt die Stelle.
Ein in `policy.json` vorgegebenes Passwort steht im Klartext und ist für alle Benutzer des PCs lesbar.
Ist die Einrichtung noch nicht vollständig (z. B. Passwort fehlt), erscheint sie auch bei `AllowSettings: false`.
Änderungen an den Vorgaben gelten nach einem Neustart des Programms.

## Android (Wandtablet)

Für Innenstationen mit Android 10 oder neuer (getestet wird mit dem Dnake A416) gibt es `SipIntercom.apk` im
selben Release. Sie hat dieselbe Bedienung: Klingeln mit **Annehmen**/**Ablehnen**, im Gespräch Video mit
**Tür öffnen**, **Stumm** und **Auflegen**.

1. `SipIntercom.apk` auf das Tablet bringen (USB-Stick, Download im Browser oder `adb install SipIntercom.apk`)
   und installieren. Dafür muss in den Android-Einstellungen die Installation aus dieser Quelle erlaubt sein.
2. App starten, Mikrofon erlauben, **Akku-Optimierung ausschalten** und **„Über anderen Apps einblenden“ erlauben**
   (Android fragt beim ersten Start nacheinander danach). Ohne Akku-Ausnahme kann Android die Anmeldung im Ruhezustand
   beenden; ohne „Über anderen Apps einblenden“ darf die App weder nach dem Einschalten noch beim Klingeln von selbst
   nach vorne kommen und zeigt dann nur eine Benachrichtigung.
3. Die Einrichtung öffnet sich von selbst: SIP-Server, Benutzer, Passwort, optional Namen der Sprechstellen und der Türcode.

Der Startbildschirm zeigt oben links die Anmeldung, oben rechts Wochentag und Datum, in der Mitte groß die Uhrzeit
und darunter *Nicht stören* und *Einstellungen*. Meldungen wie „Die Sprechstelle hat aufgelegt.“ verschwinden nach
einer Minute.

Die App bleibt im Hintergrund angemeldet; das zeigt die dauerhafte Benachrichtigung *SIP-Intercom* mit dem
Anmeldestatus. Beim Klingeln kommt der Anrufbildschirm nach vorne, auch bei gesperrtem oder dunklem Display.
Nach dem Einschalten des Tablets startet sie von selbst und öffnet sich (abschaltbar in den Einstellungen).

**Als Startbildschirm (Kiosk):** Die App kann als Startbildschirm (Launcher) gewählt werden. Dann zeigt das Tablet
nur noch die Sprechstelle; die Home-Taste führt immer zu ihr zurück. Android fragt beim ersten Druck auf Home,
welcher Startbildschirm verwendet werden soll, oder unter *Einstellungen → Apps → Standard-Apps → Startbildschirm*.

**Vorgaben des Administrators (Android):** Langer Druck auf den Titel *SIP-Intercom* öffnet nach einer Admin-PIN
die Admin-Einstellungen (beim ersten Mal wird die PIN festgelegt). Dort lässt sich jedes Feld mit *Festlegen* für die
Benutzer sperren und der Einstellungen-Knopf ganz ausblenden. Gespeichert wird das als `policy.json` im
App-Speicher, im selben Format wie unter Windows. Nach fünf falschen PINs ist die Eingabe eine Minute gesperrt.

Das Video dekodiert der Hardware-Decoder des Tablets (H.264 oder VP8), FFmpeg ist nicht nötig. Die Einstellungen
liegen im Speicher der App (`appsettings.json`, gleiches Format wie unter Windows); das Log zeigt
`adb logcat -s SipIntercom`.

**Updates (Android):** Wie unter Windows aus dem Update-Ordner, hier aber nur über eine http(s)-Adresse
(Netzwerkfreigaben gehen unter Android nicht). Das Release legt `SipIntercom.apk` neben die exe und trägt sie in der
`version.json` ein (`AndroidFile`, `AndroidSha256`). In den Einstellungen unter *Update-Quelle* die Adresse eintragen,
z. B. `http://intranet/sipintercom/`. Die App prüft eine Minute nach dem Start und danach alle
`Update.CheckIntervalHours` Stunden, lädt eine andere APK, prüft die Prüfsumme und installiert sie, sobald weder ein
Anruf klingelt noch ein Gespräch läuft. Von Hand: *Nach Updates suchen* unten in den Einstellungen (Benutzer und Admin). Daneben steht, wann zuletzt geprüft wurde und wann die nächste Prüfung ansteht; dasselbe zeigt *Status abfragen* im Admin-Tool. Die Einstellungen
bleiben bei Updates erhalten. Schlägt eine Prüfung fehl, versucht die App es nach 15 Minuten erneut.

HTTPS: Die App vertraut den Roots von Android und zusätzlich der *GlobalSign Root E46*, die Android 10 noch nicht
kennt (`Resources/xml/network_security_config.xml`). Für einen Server mit einer Root, die auch dort fehlt, das
Zertifikat als `.pem` nach `Resources/raw` legen und in dieser Datei eintragen.

Ohne weiteres fragt Android bei jedem Update am Tablet nach (und beim ersten Mal, ob die App Apps installieren darf).
**Ohne Rückfrage** geht es, wenn die App Geräteeigentümer (Device Owner) ist. Das wird einmalig per adb eingerichtet,
auf dem Tablet darf dafür kein Konto angemeldet sein:

```
adb shell dpm set-device-owner io.github.jniklas2.sipintercom/.AdminReceiver
```

Als Geräteeigentümer erteilt sich die App außerdem das Mikrofon-Recht selbst und bleibt fest der Startbildschirm.
Dazu kommt der **Kiosk-Modus** (Standard an, abschaltbar in den Admin-Einstellungen): Die App fixiert sich, Home- und
Übersicht-Taste, Statusleiste, Benachrichtigungen und Sperrbildschirm sind gesperrt, die Android-Einstellungen also
nicht mehr erreichbar. Navigations- und Statusleiste sind dabei ausgeblendet (Wischen vom Rand zeigt sie kurz, ihre
Tasten tun aber nichts). Wer an das System muss, öffnet die Admin-Einstellungen (langer Druck auf den Titel, PIN) und
schaltet den Kiosk-Modus vorübergehend ab.
Aufheben lässt sich das nur in den Admin-Einstellungen (*Geräteeigentümer entfernen*) oder durch Zurücksetzen auf
Werkseinstellungen.

### Tablets übers Netzwerk einrichten (`SipIntercomAdmin.exe`)

Das Admin-Tool aus dem Release richtet beliebig viele Tablets in einem Durchgang ein, ohne sie anzufassen. Dafür muss
am Tablet adb übers Netzwerk an sein (beim Dnake A416 ab Werk auf Port 5555) und TCP 5555 vom Admin-PC erreichbar sein.

**Sicherheit:** Der Dnake A416 nimmt adb übers Netzwerk ohne Rückfrage an. Wer Port 5555 erreicht, kann das Tablet
also vollständig steuern (Apps installieren, Einstellungen und SIP-Passwort auslesen). Port 5555 deshalb in der Firewall
nur vom Admin-PC aus erlauben und die Tablets in ein eigenes Netz legen.

1. `SipIntercomAdmin.exe` starten. Fehlt adb, bietet das Tool an, die Android Platform-Tools von Google zu laden
   (nach `%LOCALAPPDATA%\SipIntercom\platform-tools`); alternativ `adb.exe` mit `AdbWinApi.dll` neben das Tool legen.
2. `SipIntercom.apk` auswählen (leer lassen, um nur Einstellungen zu ändern), Server, Port, lokalen Port
   (Quell-Port der App, beim Dnake A416 nicht 5070/5071), Sprechstellen, Türcode,
   Update-Quelle und Admin-PIN eintragen.
3. Je Tablet IP-Adresse, Nebenstelle und Passwort eintragen und **Alle einrichten** drücken.

Je Tablet: verbinden (fragt das Tablet *USB-Debugging zulassen?*, bestätigen; der Dnake A416 fragt nicht), App installieren bzw.
aktualisieren, Geräteeigentümer setzen, „Über anderen Apps einblenden“, Mikrofon und Akku-Ausnahme erteilen,
Einstellungen, Vorgaben, PIN und Kiosk-Modus übertragen, Datum, Uhrzeit und Zeitzone vom Admin-PC übernehmen
(als Geräteeigentümer; abschaltbar) und optional einen NTP-Server eintragen, nach dem das Tablet die Uhr selbst
nachstellt. Außerdem gleicht die App als Geräteeigentümer nach jeder erfolgreichen Anmeldung an der Anlage die Uhr
mit diesem NTP-Server ab (ohne Eintrag `time.android.com`, höchstens alle 10 Minuten); das Ergebnis steht im
Status. Zum Schluss öffnet sich die App. Mit *Eingetragene Werte festlegen* sind
alle Werte am Tablet gesperrt. Das lässt sich jederzeit wiederholen, z. B. nach einem Passwortwechsel.

Das Tool setzt alle Optionen der App: neben Anlage und Tür auch Anmeldedauer, Keep-Alive, DTMF-Tondauer, Klingelton,
Update-Intervall, Autostart sowie Diagnose-Log und SIP-Mitschnitt. *Anzeigen* neben der Admin-PIN macht sie lesbar.

Die Tablets werden gleichzeitig eingerichtet (bis zu vier auf einmal); jede Zeile im Protokoll beginnt mit der IP.
Selten gebrauchte Optionen und die Diagnose blendet *Ansicht → Erweitert und Diagnose* ein.

**Windows-Vorgaben:** *Datei → Windows-Vorgaben erstellen …* schreibt die gemeinsamen Einstellungen für die
Windows-App in einen Ordner: `policy.json` (nach `%ProgramData%\SipIntercom`), dasselbe als
`SipIntercom-Vorgaben.reg` für `HKLM\Software\Policies\SipIntercom` (z. B. per GPO) und eine `appsettings.json` als
Vorlage, bei der die Einrichtung nur noch Nebenstelle und Passwort fragt. Mit *Werte festlegen* sind die Werte
festgelegt (`Enforced`), sonst nur vorbelegt (`Defaults`).

**EXE mit Vorgaben:** *Datei → Windows-EXE mit Vorgaben versehen …* hängt dieselben Einstellungen (Anlage,
Update-Quelle usw.) an `SipIntercom.exe` an. Gewählt wird ein Ordner mit `SipIntercom.exe` und `version.json` aus dem
Release, am besten gleich der Update-Ordner; die `version.json` bekommt die neue Prüfsumme, APK-Einträge bleiben. Jede
Kopie dieser EXE kennt dann Anlage und Update-Server, die Einrichtung fragt nur noch Nebenstelle und Passwort, und
Updates aus dem Ordner behalten die Vorgaben. Nach jedem neuen Release wiederholen: Die EXE auf GitHub enthält
absichtlich keine Vorgaben (das Repo ist öffentlich). Die angehängten Werte haben die niedrigste Priorität;
`policy.json` und Registry gehen vor.

**Ferndiagnose:** *Status abfragen* zeigt je Tablet Version, Anmeldung an der Anlage, letzten Fehler, Geräteeigentümer,
Kiosk und Rechte. *Ausgewähltes holen* legt je nach Auswahl Status, App-Logs, Systemprotokoll (logcat) und
ein Bildschirmfoto nach `Dokumente\SipIntercom-Diagnose\<Zeit>\<IP>` und öffnet den Ordner. Beides gilt für die ausgewählten Tablets, sonst für alle.
Für mehr Details vorher *Diagnose-Log* (und bei Bedarf *Alle SIP-Nachrichten*) einschalten und neu einrichten.

**Versionen abrufen** liest von allen Tablets die installierte App-Version in die Spalte *Version* und schreibt eine
Übersicht ins Protokoll (z. B. „0.4.6 (5×), 0.4.5 (1×)“); per Rechtsklick geht das auch nur für die ausgewählten.

**Rechtsklick in der Liste** ändert an den ausgewählten Tablets sofort etwas, ohne das Profil anzufassen: Kiosk-Modus
aus/an, Einstellungen ein-/ausblenden, App neu starten, Gerät neu starten (mit Rückfrage), sofort nach Updates suchen, Status abfragen. Das gilt
bis zum nächsten *Einrichten*, das die Werte aus dem Profil wieder setzt.

Die Liste wird in `%APPDATA%\SipIntercom\admin-profile.json` gespeichert und lässt sich als Profil exportieren.
Beides enthält die SIP-Passwörter und die PIN im Klartext, also nur auf dem Admin-PC ablegen.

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

### Nicht stören

Damit es nicht klingelt: der Knopf *Nicht stören* im Fenster bzw. auf dem Startbildschirm des Tablets, unter Windows
auch im Infobereich (30 Minuten bis 4 Stunden oder *Bis zum Ausschalten*). Ist es an, wird der Knopf orange und zeigt,
bis wann. Ein Neustart des Programms bzw. Tablets
beendet es. Dazu kommt ein Zeitplan in den Einstellungen (`DoNotDisturb.Schedule`), z. B.
`Mo-Fr 22:00-06:30; Sa-So 00:00-24:00`: Tage `Mo Di Mi Do Fr Sa So`, Bereiche mit `-`, Listen mit `,` oder `täglich`;
eine Zeit über Mitternacht gehört zum Tag, an dem sie beginnt. *Ausschalten* während einer geplanten Zeit gilt bis zu
deren Ende.

`DoNotDisturb.Mode` legt fest, was ein Anruf dann tut: `silent` (Standard) zeigt ihn ohne Klingelton (am
Tablet wie gewohnt; unter Windows kommt das Fenster nicht nach vorn, stattdessen eine stille Windows-Benachrichtigung
mit *Annehmen* und *Ablehnen*, ein Klick darauf öffnet das Fenster);
`reject` weist ihn als besetzt ab, angezeigt wird nichts. Beides lässt sich wie alle Einstellungen per Vorgabe
festlegen; im Admin-Tool gibt es einen gemeinsamen Zeitplan und je Tablet einen eigenen (Spalte *Nicht stören*).
`DoNotDisturb.Enabled: false` nimmt die Funktion ganz heraus (kein Knopf, kein Zeitplan). Im Admin-Tool gilt
*Knopf auf allen Tablets anzeigen* für alle, die Spalte *NS-Knopf* weicht je Tablet davon ab (*anzeigen* bzw.
*ausblenden*); für Windows über die Vorgaben.

## Fehlersuche

Logdateien: `%LOCALAPPDATA%\SipIntercom\logs\sipintercom-<datum>.log`

- **Punkt bleibt rot:** Server, Port, Extension und Passwort prüfen (Infobereich → *Einstellungen …*). Ist der lokale Port belegt (z. B. durch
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

Für die Fehlersuche lässt sich in `appsettings.json` (siehe oben, *Konfigurationsordner öffnen*) ein ausführliches Log einschalten (danach das Programm neu starten):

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
- `src/SipIntercom.App` – WPF-Oberfläche, Infobereich, Einrichtung, Windows-Audio (NAudio), FFmpeg-Videodekodierung
- `src/SipIntercom.Android` – Android-App (Vordergrunddienst, Anrufbildschirm, AudioRecord/AudioTrack, MediaCodec-Video);
  nicht in `SipIntercom.sln`, weil sie den Android-Workload braucht:
  `dotnet workload install android`, dann `dotnet publish src/SipIntercom.Android -c Release`
- `src/SipIntercom.Admin` – `SipIntercomAdmin.exe` (WPF), richtet die Android-Tablets per adb ein; der Ablauf
  selbst steht in `SipIntercom.Core/Provisioning`
- `tests/SipIntercom.Core.Tests` – Unit-Tests und Ende-zu-Ende-Tests über Loopback (simulierte Sprechstelle)

FFmpeg (8.1, nur die Video-Decoder H.264, H.265, VP8 und VP9, LGPL) wird mit `build/build-ffmpeg.sh` unter Linux
mit mingw-w64 gebaut (ca. 5 MB statt über 100 MB für ein vollständiges FFmpeg) und beim Release in die exe eingebettet:

```bash
sudo apt-get install -y mingw-w64 nasm
build/build-ffmpeg.sh ffmpeg-win64
dotnet publish src/SipIntercom.App/SipIntercom.App.csproj -c Release -r win-x64 -p:FFmpegDir=$PWD/ffmpeg-win64 -o publish
```

Beim Start entpackt die App die DLLs einmalig nach `%LOCALAPPDATA%\SipIntercom\ffmpeg\<hash>`. Liegt neben der exe
ein Ordner `ffmpeg` mit eigenen FFmpeg-8.1-DLLs (z. B. aus einem [BtbN-Build](https://github.com/BtbN/FFmpeg-Builds/releases),
`win64-lgpl-shared-8.1`), wird stattdessen dieser verwendet. Für lokale Builds ohne `FFmpegDir` ist das der Weg zum Testen.

### Release erstellen

Ein Release wird von GitHub Actions automatisch gebaut und veröffentlicht:

```bash
git tag v1.0.0
```

```bash
git push origin v1.0.0
```

Alternativ: *Actions → Release → Run workflow* und die Version eingeben. Der Workflow baut FFmpeg (gecacht), testet,
baut eine eigenständige `SipIntercom.exe` mit eingebettetem FFmpeg und hängt sie zusammen mit der `version.json`
für die automatischen Updates an das GitHub-Release.

Dazu kommen `SipIntercomAdmin.exe` (Tablets einrichten) und `SipIntercom.apk`, Letztere nur, wenn die
Repository-Secrets `ANDROID_KEYSTORE` (Keystore als Base64, Alias
`sipintercom`) und `ANDROID_KEYSTORE_PASSWORD` gesetzt sind. Android installiert ein Update nur, wenn es mit
demselben Schlüssel signiert ist: den Keystore deshalb sicher aufbewahren und nie austauschen.

Den Release-Text schreibt `build/release-notes.py`: alle Commits seit dem letzten Release (bei einer stabilen Version
seit der letzten stabilen), nach Windows-App, Android-App, Admin-Tool, „Alle Apps“ (nur gemeinsamer Code) und „Build
und Doku“ sortiert, je mit der ersten Zeile der Commit-Nachricht. Gute Changelogs brauchen also aussagekräftige erste
Zeilen. Vorschau lokal: `python3 build/release-notes.py 1.0.0`.

## Lizenzen

Verwendet [SIPSorcery](https://github.com/sipsorcery-org/sipsorcery) (BSD-3-Clause) und
[FFmpeg](https://ffmpeg.org) (LGPL 2.1, Lizenztext liegt nach dem Start mit den entpackten DLLs unter
`%LOCALAPPDATA%\SipIntercom\ffmpeg`; Quellcode-Stand und Build-Optionen siehe `build/build-ffmpeg.sh`). Das Audio-Endgerät
basiert auf `WindowsAudioEndPoint` aus [SIPSorceryMedia.Windows](https://github.com/sipsorcery-org/SIPSorceryMedia.Windows)
(BSD-3-Clause), das Tray-Symbol nutzt [H.NotifyIcon](https://github.com/HavenDV/H.NotifyIcon) (MIT).
