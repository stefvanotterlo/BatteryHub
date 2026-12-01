# BatteryHub

BatteryHub toont de batterij van al je draadloze apparaten (muizen, toetsenborden, koptelefoons en AirPods) direct in de Windows-taakbalk.

## Wat het doet

- **Batterijbalk in de taakbalk.** Naast de systeempictogrammen, buiten het ^-mapje, staat per apparaat een pictogram met het percentage en een gekleurd balkje: groen, oranje of rood, en blauw tijdens het laden. Ga er met de muis overheen voor details.
- **Meer apparaten:**
  - Logitech-muizen en -toetsenborden achter een USB-ontvanger (Bolt, Unifying, Lightspeed), via HID++ 2.0.
  - Xbox- en andere gamecontrollers, via `Windows.Gaming.Input`.
  - Telefoons en andere Bluetooth LE-apparaten met de standaard batterijdienst (GATT 0x180F).
  - Sony- en Bose-koptelefoons via hun eigen protocol, met L/R/case bij Sony-oordopjes.
- **Verbinden en loskoppelen** van Bluetooth-audio (AirPods, koptelefoons, speakers) met één klik in de popup of via het apparaatmenu. Dit is dezelfde techniek als de knop **Verbinden** van Windows.
- **Noise cancelling (proef)** voor Sony en Bose, via het apparaatmenu.
- **Meldingen** bij verbinden ("AirPods verbonden: L 80% · R 70% · case 60%") en bij volledig opgeladen. Beide zijn aan of uit te zetten onder *Meldingen*.
- **Stijlen voor de taakbalk:** getallen, ringen, batterij-icoontjes of alleen een gekleurde stip. Tijdens het opladen loopt er een glans over het balkje. Optioneel toont de tooltip "nog ± 4 dagen", en optioneel staat de balk op alle schermen.
- **Bureaublad-widget:** een klein, doorzichtig blok onder je vensters. Sleep het waarheen je wilt; dubbelklik opent BatteryHub.
- **Eigen namen en iconen:** via het apparaatmenu → "Naam en icoon aanpassen…".
- **Opladen:** een pagina met wat er vandaag aan de lader moet, wat binnenkort, en wat geen haast heeft.
- **Vergaderbewaker:** begint er binnen 15 minuten een afspraak in Outlook (klassiek) en is je koptelefoon bijna leeg, dan krijg je een seintje. Er wordt alleen lokaal gelezen.
- **Onderhoudsmeldingen:** een seintje als een apparaat al 3 weken geen verbinding heeft gehad.
- **Statuspagina voor je telefoon** (standaard uit): `http://<ip van je pc>:8765`, met een pincode van 6 cijfers. Na 5 foute pogingen wordt dat adres 5 minuten geblokkeerd.
- **Automatische updates** via [GitHub Releases](https://github.com/stefvanotterlo/BatteryHub/releases): melding en knop **Bijwerken** in de app.
- **Laatst bekende stand.** Verliest een apparaat de verbinding (AirPods terug in de case, muis uit), dan blijft het op zijn plek staan met de laatste waarden, gedimd en met "laatst gezien". Zodra het weer verbindt, wordt het live bijgewerkt. Dit wordt bewaard in `%APPDATA%\BatteryHub\devices.json`. Via rechtsklik → "Vergeten" haal je een apparaat weg dat je niet meer gebruikt.
- **Verslepen.** Pak de balk vast en sleep hem in zijn geheel naar elke plek in de taakbalk. De plek wordt opgeslagen (als deel van de taakbalkbreedte) en blijft na een herstart behouden. "Positie herstellen" zet hem terug naast de klok.
- **Compact overzicht.** Klik op de balk voor alle apparaten op een rij. Bij AirPods zie je links, rechts en de case apart.
- **Groot venster.** Het tabblad *Apparaten* toont per apparaat een kaart met een grafiek van de laatste 24 uur. Op het tabblad *Instellingen* stel je alles in.
- **Instellingen:** positie herstellen, apparaten per stuk verbergen, laptopbatterij tonen, niet-verbonden apparaten tonen, melding bij lage batterij (uit / 10–30%), starten met Windows, en optioneel losse pictogrammen in het systeemvak.
- **Rechtsklik op de balk** opent het menu.

## Hoe het werkt

| Bron | Apparaten |
|---|---|
| Windows Bluetooth-batterij-eigenschap (`{104EA319-…} 2`) | Bluetooth LE-muizen en -toetsenborden, Bluetooth-headsets die hun batterij via HFP melden |
| Apple BLE-advertenties (proximity pairing, company id `0x004C`) | AirPods en Beats. Alleen voor het model dat aan deze pc gekoppeld is, zodat AirPods van anderen worden genegeerd |
| `SystemInformation.PowerStatus` | De laptop zelf |

De balk is een transparant venster dat als child-venster in de Windows-taakbalk (`Shell_TrayWnd`) staat, direct links van het systeemvak (`TrayNotifyWnd`). Als Verkenner opnieuw start, hangt BatteryHub zichzelf vanzelf weer in.

Instellingen en geschiedenis staan in `%APPDATA%\BatteryHub\`.

## Installeren als app

BatteryHub installeert zich per gebruiker, zonder beheerdersrechten:

- De app komt in `%LOCALAPPDATA%\Programs\BatteryHub\BatteryHub.exe`. Dat is één zelfstandige exe, waar .NET al in zit.
- Er komt een snelkoppeling in het **Startmenu**.
- De app verschijnt in **Instellingen › Apps**, waar je hem ook verwijdert. Bij het verwijderen kies je of je instellingen en geschiedenis bewaard blijven.
- **Starten met Windows** zet je aan of uit in de app onder *Instellingen › App en opstarten*.

Bouwen en (opnieuw) installeren, ook na een wijziging in de code:

```powershell
powershell -ExecutionPolicy Bypass -File tools\publish.ps1 -Install
```

Zonder `-Install` krijg je alleen `publish\BatteryHub.exe`. Die kun je naar een andere pc kopiëren: dubbelklik erop en kies in de app *Instellingen › Installeren*.

## Bouwen en starten (ontwikkelen)

Vereist de .NET 8 SDK.

```powershell
dotnet build -c Release
.\bin\Release\net8.0-windows10.0.19041.0\BatteryHub.exe
```

Opties:

- Zonder opties opent BatteryHub het grote venster. Draait BatteryHub al, dan komt het venster naar voren.
- `--tray` start stil, zonder venster. Dit gebruikt "Starten met Windows".
- `--show` opent direct het compacte overzicht.
- `--dump <bestand>` schrijft een diagnose (alle Bluetooth-apparaten plus 15 s aan Apple-advertenties) naar een tekstbestand.

## Icoon

Het app-icoon (`Assets\BatteryHub.ico`) is een groene tegel met een batterij die per blokje vult. Het wordt gegenereerd door een script, met een vereenvoudigde versie voor 16–24 px. Na een aanpassing maak je het zo opnieuw aan:

```powershell
powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1
```

## Bekende beperkingen

- Apparaten met een eigen USB-ontvanger (Logitech Unifying/Bolt, HP-dongles) geven hun batterij niet via Windows door. Daarvoor is ondersteuning van HID++ of een fabrikant-protocol nodig.
- AirPods melden per 10%, en alleen als ze uit de case zijn of de case open is.
- De balk staat alleen op de taakbalk van het hoofdscherm.
