# Plan: Fehler im Jobpfad vor dem Release finden

Anlass: ST1 und ST2 (`design/open-findings.md`, Abschnitt "Found on the lab printer: job lost after two filament monitor recoveries"). Ein Job blieb in DSF 3.7.1-rc.1+mp.1 nach der automatischen Filament-Recovery 6,5 h pausiert, während RRF weiterdruckte, und ging danach verloren. Der Fehler zeigte sich beim ersten echten Druck nach dem Release.

Ziel: Ein Fehler, der beim ersten Druck auffällt, fällt vorher auf, im Unit-Test (CI, jeder PR und jeder Upstream-Sync) oder spätestens im Lab-Lauf vor dem Tag. Nicht Ziel: fehlerfreie Releases.

Stand der Belege: DSF `origin/v3.7-dev` d9a9bf02c, RRF 00da63feb (Submodul-Pin von 3.7.1-rc.1+mp.1), chx350-config Branch `3.7` 813c5b1, wiki-content f6ab2e6.

## 1. Wie der Fehler ins Release kam

| Zeit (2026-11-27) | Ereignis | Beleg |
|---|---|---|
| 12:25-13:54 UTC | Lab-Lauf auf den Release-Bäumen bestanden | `lab-test-plan.md:1022` |
| 12:40 UTC | Upstream ae85dd5b5 "M24 that only releases a feed hold keeps a paused job paused": neues `await model.WaitForFullUpdateAsync(cancellationToken)` im Executed-Handler von M24 | `git show ae85dd5b5` |
| Nachmittag | Sync #268 (cc2429097, 6bb45eb72) mit Tests `FeedHoldResume.cs` (249d39f95, 34b4d171c), ohne neuen Lab-Lauf freigegeben ("just a host test for the small feedhold change") | `lab-test-plan.md:1065` |
| 18:28 UTC | Tag v3.7.1-rc.1+mp.1 | `git for-each-ref refs/tags` |
| 23:38 UTC | Erster Druck: `filament-error.g` endet mit `M24` / `M99`, das Abort des `M99` bricht das Warten des M24 ab, `JobProcessor.Resume` entfällt (ST1) | `open-findings.md`, ST1 |

Auch mp.2 (Tag 08:01 UTC am 2026-11-28, M-5 auf der Maschine erst 14:37 UTC, `lab-test-plan.md:1067-1072`) und mp.3 (Tag 2026-11-29, kein Lauf in Abschnitt 14) wurden ohne Lab-Lauf vor dem Tag veröffentlicht.

## 2. Warum es kein Test gefunden hat

- **B1: Der Test prüfte die Änderung, nicht die Aufrufer.** `FeedHoldResume.cs:108` sendet `M24` über `Host.ExecuteAsync`, also auf dem HTTP-Kanal (`FakeFirmwareHost.cs:202`). Der Token eines Codes hängt aber von seinem Ursprung ab: ein Code aus einem Makro trägt den Token der Makrodatei (`Files/MacroFile.cs:346`), und `MacroFile.Abort` bricht ihn ab (`:234-241`). Der Executed-Handler bekommt genau diesen Token (`Codes/Pipelines/Executed.cs:92`). Die CHX ruft `M24` an genau einer Stelle auf, in `sys/filament-error.g:164`, und direkt danach folgt `M99` (`:165`). Kein Test kannte dieses Muster.
- **B2: Abdeckung misst hier das Falsche.** `JobProcessor.cs` und `MacroFile.cs` sind kritische Komponenten mit 80 % Ziel (`src/UnitTests/coverage.py:32-42`), und `FeedHoldResume` lief durch die neuen Zeilen. Der Fehler liegt im Ursprung des Codes und in einer Verschachtelung (Abort während des Wartens), nicht in einer unerreichten Zeile. Ein Diff-Coverage-Gate hätte ihn nicht gefunden.
- **B3: Die Fake-Firmware pausiert keinen Druck.** `FakeFirmware.cs:2131` wirft `NotSupportedException("The fake firmware does not pause prints")`. Die Tests rufen `JobProcessor.Pause` direkt auf (`MacroResumeBeforeM99.cs`, `FeedHoldResume.cs`, `PauseWhileWaitingForResume.cs`). Damit laufen weder `LinkService.HandlePrintPaused` (`Link/LinkService.cs:1017`) noch die Pause-Zustände von RRF (`M25` in `GCodes2.cpp:1363-1403`, `M226` in `:1331-1361`, `M24` in `:1227-1290`, `GCodes4.cpp:558-613`). Abläufe wie "Event-Makro pausiert mit `M25` und setzt mit `M24` fort" lassen sich so nicht nachstellen. Stand 2026-11-30: mit U1 behoben (#282), die Fake-Firmware pausiert mit `FakeFirmware.EmulatePrinting` wie RRF.
- **B4: Kein Lab-Test pausiert einen Job.** `JobSimulation.cs:31` schließt Pausen aus, RG-22 (`M32`) lief noch nie und pausiert auch nicht (`lab-test-plan.md:165`, `:1033`), ST4 ist offen. Ein voller Lab-Lauf nach #268 hätte ST1 also auch nicht gefunden.
- **B5: Geprüfter und getaggter Baum fielen auseinander.** Nichts zeigt vor dem Tag an, dass sich Laufzeitcode seit dem letzten bestandenen Lab-Lauf geändert hat. Die Ausnahme war bewusst entschieden, ihr Risiko (Jobpfad geändert, kein Lab-Test dafür) stand aber nirgends.

Die Stelle ist ein Brennpunkt. Seit 2026-11-23 haben 18 Commits mit "Fix" oder "Bug" im Titel `JobProcessor.cs`, `MacroFile.cs` oder `CodeFile.cs` geändert (`git log --no-merges --since=2026-11-23 origin/v3.7-dev -- src/DuetControlServer/Files/{JobProcessor,MacroFile,CodeFile}.cs`, Fork und Upstream, ST2 doppelt). Fünf Fehler gehören zur selben Klasse "Lebensdauer von Cancellation-Tokens": L7 (#204), die Codes vor einer unlesbaren Jobzeile (91555b8fc), `M99` im verschachtelten Makro (upstream 4f333e8cc), ST1 und ST2 (#272). Drei davon kamen mit einer Upstream-Änderung der Token-Semantik (2cbc04ae, d108e9767, ae85dd5b5), ST2 ist älterer Upstream-Code, dessen Fenster erst ST1 und das Update-Warten von ae85dd5b5 erreichbar machten (`open-findings.md`, ST2).

## 3. Was "Ist-Zustand einfrieren" heißt

Eingefroren wird nicht der Code von DSF, sondern das Verhalten, auf das sich die CHX verlässt. Quelle ist chx350-config (158 Dateien unter `sys` und `macros`, davon 116 mit Endung `.g`; die DWC-Makros unter `macros` haben keine Endung). Die Jobsteuerung dort:

| Muster | CHX-Stelle | Gefahr für DSF |
|---|---|---|
| J1 Event-Makro pausiert mit `M25` | `filament-error.g:132`, `:145`, `:175`; `driver-error.g:20`; `heater-fault.g:7`; `expansion-timeout.g:4`; `expansion-reconnect.g:4` | Pause aus einem Makro, Makro läuft danach weiter |
| J2 Event-Makro setzt mit `M24` fort und kehrt mit `M99` zurück | `filament-error.g:164-165` | ST1 |
| J3 `pause.g` führt die Recovery aus, während der Status "pausing" ist | `pause.g:33`, `filament-error.g:137-145` | `M24` wird ignoriert, `M25` abgelehnt |
| J4 `start.g` und `print/prepare.g` brechen den Jobstart mit `M0` oder `M2` ab | `start.g:7`, `:11`, `:35`, `:44`, `:59`, `:88`; `prepare.g:16`, `:20`, `:46`, `:61`, `:71`, `:77`, `:112` | Abbruch aus einem Systemmakro des Jobs |
| J5 `daemon.g` löst mit `M957` ein Event aus | `daemon.g:360` | Event-Makro auf einem anderen Kanal während des Drucks |
| J6 `tick.g` startet ein Makro auf einem anderen Kanal | `self-test/tick.g:56` (`M98.1 S0 W500`) | Kanalwechsel während eines Jobs |
| J7 Bediener über DWC oder Panel: `M25`, `M24`, `M25.1`, `M0`, auch während Pause oder Resume | HTTP | ST2 |
| J8 `M99` und `abort` in Makros | `M99` 319 Zeilen in 69 Dateien, `abort` in `homeall.g:7`, `homex.g:27`, `homey.g:36`, `homez.g:7`, `homeu.g:12` | Abort eines Makros während eines Handlers |
| J9 Bediener wechselt im pausierten Job das Filament und setzt mit `M24` fort (Stand 2026-11-30) | HTTP: `maintenance/change-filament` (`page: [start, job]`, :5), dann `resume.g:19` (`T R1`) | `M702`, `M701`, `M703` und eine Kalibrierung im pausierten Job, Verschachtelung 10 von 10 |

`M112` (23 Zeilen) bleibt draußen, weil Not-Aus-Schleifen auf dem Lab-Drucker nicht erlaubt sind.

Diese Tabelle ist das Inventar. Jedes Muster bekommt einen Unit-Szenariotest und, wo es ohne Bewegung und Heizen geht, einen Lab-Test.

### DSF bezieht sich auf einen festen Stand von chx350-config

Die CHX-Makros sind Teil des Prüflings: Über G-Code lässt sich der Drucker so verändern, dass DSF abstürzt oder hängt. Beispiele aus dem Fork: ein tief verschachtelter Ausdruck beendete DCS mit einem Stack Overflow (DSF #218, `open-findings.md:849`), ein großes verschachteltes globales Array brachte die Modell-Updates zum Stillstand (Meltingplot/RepRapFirmware#113 und #114, DSF #239), `M409` und `M122` aus Makros blockierten in mp.7 Kanäle (`HANDOVER-dsf-m409-unbuffered-deadlock.md`). `fileexists` und `fileread`, 40 und 7 Aufrufe in der CHX, wertet DSF selbst aus (`Codes/Meta/Functions.cs:28-29`). Deshalb:

- **K1 Pin.** chx350-config wird Submodul von DSF, wie RRF und Duet3Expansion unter `firmware/` (#142). Beide Repositories sind öffentlich, CI braucht kein Geheimnis. Der Pin ist der Stand, den das Image des Lab-Druckers ausliefert (D7, entschieden). Umgesetzt in Phase 0: `config/chx350-config` auf 813c5b1, dem Submodul `meltingplot/chx350-config` von rpi-image-gen f8cf9df (am 2026-11-30 auch die Spitze von Branch `3.7`). CI holt nur dieses Submodul (`.github/workflows/unit-tests.yml`), lokal `git submodule update --init config/chx350-config`. `DSF_CHX_CONFIG` zeigt die Tests auf einen anderen Stand (für K4).
- **K2 Tests lesen die echten Makros.** Szenarien (U2) und Makro-Smoke (U10) laden die Dateien aus dem Pin, keine Kopien. Gekürzte Abschnitte nennen die Zeilen im Pin, so fällt eine Änderung beim Pin-Update auf. Erster Schritt in Phase 0: `src/UnitTests/Chx/JobControlInventory.cs` hält das Inventar dieses Abschnitts mit Datei und Zeile im Pin (40 Zeilen) und schlägt fehl, sobald der Pin eine Zeile mit Jobsteuerung hinzufügt, verschiebt oder entfernt. Die Fehlermeldung enthält die neue Liste, verschobene Zeilen behalten ihr Muster, neue stehen als `J?`. Das ist L4 in CI, gegen den Pin statt gegen den Drucker. Für U10 und U11 wichtig: Der Drucker führt die Makros nicht in der Form des Pins aus. Das Image versieht jede Zeile unter `sys` und `macros` mit Zeilennummer und CRC-16 (rpi-image-gen `meltingplot/layer/mp-dsf.d/bin/mp-dsf-configure:82-105`, Werkzeug `tools/gcode_crc.py add sys macros --crc --strict` aus dem Pin), außer `sys/dsf-config.g` und den Mustern aus `protected.list` (`sys/config-override.g`, `sys/overrides/*`, `sys/generated/*`, Filamentdateien). DSF prüft diese CRCs. Die Tests laden die Makros deshalb in derselben Form, sonst laufen sie über einen anderen Lesepfad von DSF als die Maschine. K5 vergleicht ebenfalls die umgewandelten Dateien.
- **K3 Pin-Update als PR.** Ein Update des Pins ist ein eigener PR in DSF, CI lässt alle CHX-Tests laufen. Eine Konfiguration, die DSF bricht, fällt dort auf.
- **K4 Gegenrichtung.** Ein Workflow in chx350-config checkt DSF `v3.7-dev` aus und lässt die CHX-Tests von DSF mit der Konfiguration des PRs laufen. So fällt eine Makroänderung, die DSF bricht, schon im PR der Konfiguration auf. Gehört in chx350-config, Tim entscheidet.
- **K5 Abgleich am Drucker.** Der Runner berechnet vor dem Lauf die Git-Blob-Hashes der Dateien unter `0:/sys` und `0:/macros` und vergleicht sie mit dem Pin. Abweichende Dateien stehen in der Auswertung. Das ersetzt den reinen Musterabgleich von L4 und braucht keine Versionsdatei in der Konfiguration.

## 4. Maßnahmen

### Ebene 1: Unit-Tests (CI bei jedem PR und Upstream-Sync)

**U1 Die Fake-Firmware pausiert wie RRF.** Pause-Zustände nachbauen: `notPaused`, `pausing`, `paused`, `resuming`. Dazu `M25` und `M226` (`M226 P0` ohne `pause.g`, Gcodes.md:3620; bei `M25` wirkt `P0` nur im aufgeschobenen Zweig, `GCodes2.cpp:1390-1402`), `M24` (mit `P0` ohne `resume.g`, Gcodes.md:1838, `GCodes2.cpp:1273`, und dem Zweig, der nur einen Feed Hold freigibt, `:1228-1241`), den Aufruf von `pause.g` und `resume.g` als Makroanfrage nur bei referenzierten Achsen (`GCodes4.cpp:558-566`, `GCodes2.cpp:1273`), die Anfrage `PrintPaused` mit Dateiposition und `state.status` aus diesen Zuständen. Grundlage ist der RRF-Code oben, nicht die Beschreibung hier. Bestehende Tests bleiben unverändert, neue Szenarien nutzen das Modell. Stand 2026-11-30: umgesetzt nach RRF 00da63feb, zuschaltbar über `FakeFirmware.EmulatePrinting` (ohne den Schalter verhalten sich die Druck-Codes wie vorher). Dazu Ereignisse über `M957` und `FakeFirmware.RaiseEvent` (Makro auf Autopause mit D, B, P und S, sonst die Standardaktion), `PrintStopped`, das Jobende mit `stop.g` und die Dateianfragen der Firmware an DSF. `Codes/FilamentErrorPauseResume.cs` spielt ST1 über diesen Pfad nach und schlägt ohne den Fix fehl. Nicht nachgebaut: Bewegung und Positionen, Heizungen, `M0`/`M1`/`M2` im Druck, `M600`, Simulation, `SaveResumeInfo`, File2-Gabelung (Liste im Kopf von `FakeFirmware.cs`).

**U2 Szenarien aus dem Inventar.** Eine fork-eigene Testdatei pro Mustergruppe, z. B. `src/UnitTests/Codes/ChxJobPatterns.cs`. Jedes Szenario enthält den Makrotext der CHX, auf die Jobsteuerung gekürzt, mit Datei und Zeile in chx350-config, und läuft gegen einen laufenden Job der Fake-Firmware. Event-Makros fordert die Fake-Firmware an wie RRF (`FakeFirmware.RequestMacro`, `FakeFirmware.cs:370`), auf dem Kanal, den RRF für Events nutzt (vor dem Bau in RRF nachzulesen). Stand 2026-11-30: umgesetzt in `src/UnitTests/Chx/JobPatterns/` (Branch `feature/chx-job-scenarios`), eine Datei je Gruppe. Gemeinsame Basis ist `ChxJobScenario.cs`: Abzug aus `MfmRecoveryJobVirtual.PrepareModel`, `EmulatePrinting` und `EmulateMachine`, Events auf Autopause (RRF `GCodes3.cpp:1605-1658`). Der Auszug aus der Pin-Datei behält die Zeilennummern, weil DSF fortlaufende N-Nummern verlangt (`ParserAsync.cs:219-230`). Die erste Fahrt des Jobs hält der Test, bis der Schritt geprüft ist. Die Szenarien je Datei:
- `J1EventMacroPauses.cs`: `M25` in driver-error.g:20, heater-fault.g:7, expansion-timeout.g:4, expansion-reconnect.g:4 und filament-error.g:132 (Rückfall) und :175 (Rückfallebene). Das Makro läuft nach der Pause weiter.
- `J2J3FilamentRecovery.cs`: eine Recovery, die fehlschlägt (:138-165). Der Job bleibt pausiert, bis der Bediener fortsetzt. Dazu `M24` und `M25` des Bedieners, während RRF noch "pausing" meldet: `M24` wird ignoriert, `M25` mit "already paused" abgelehnt (RRF `GCodes2.cpp:1243-1246`, `:1373-1377`).
- `J4JobStartStops.cs`: `M0` und `M2` in start.g und print/prepare.g, jeweils im Stillstand und mit wartenden Fahrten, dazu `M0` in der Jobdatei selbst und die Laborprüfung von JP1 mit dem ganzen start.g.
- `J5J6MacrosOnOtherChannels.cs`: der Wächter von daemon.g:360 mit `M957` bis zum Auto-Resume, dazu tick.g:56 mit `M98.1 S0 W500` auf HTTP während des Jobs.
- `J7OperatorJobControl.cs`: `M25`/`M24`, `M25` während resume.g (abgelehnt), `M0` im pausierten und im angehaltenen Job, `M25.1`/`M24`.
- `J8MacroReturnAndAbort.cs`: `M99` in driver-error.g:11 und `abort` in homex.g:27 aus einem `G28` des Jobs.
- `J9FilamentChange.cs`: Filamentwechsel in der Pause mit den ganzen Makros des Pins, Beschreibung unten.

Ergebnis: 40 Szenarien grün in CI, keines `[Explicit]`. Der Befund JP1 (`open-findings.md`) ist widerlegt. JP1 sagte: Ein Stoppcode im Stillstand in einem Makro des Jobs fordert stop.g als Systemmakro an, DSF lehnt das ab, und der Job hängt; in der Jobdatei selbst läuft das `M0` zweimal. Laborprüfung 2026-11-30 (6 Läufe, RRF 3.7.1-rc.1+mp.1, DSF 3.7.1-rc.1+mp.2, start.g lehnt den Job bei :56-60 ab): nicht reproduziert, stop.g lief als Makro des `M0`, der Job endete sauber. JP1 nahm an, dass ein Code im ersten Aufruf noch nicht als ausführend gilt (`GCodeBuffer.cpp:1043-1057`). Das gilt nur für Textcodes. Codes von DSF sind binär und gelten ab dem Empfang als ausführend (`SbcInterface.cpp:2386-2389`, `BinaryParser.cpp:184`), also wählt RRF für einen Stoppcode immer `stoppingFromCode` (`GCodes.cpp:5118`). Die Fake-Firmware hatte denselben Fehler und folgt RRF seit 1f9234626. Die Fälle im Stillstand laufen jetzt wie die mit wartenden Fahrten. `StartGRefusesTheJobAsInTheLab` spielt die Laborprüfung mit dem ganzen start.g nach. Die Fake-Firmware stoppt mit `M0`/`M1`/`M2` wie RRF, seit 820c5b2cd auch mit `DoSync` nach RRF für File.

J2 mit `M24` und `M99` (ST1) bleibt bei `Codes/FilamentErrorPauseResume.cs` und `Chx/MfmRecoveryJobVirtual.cs` (U11).

**J9 Filamentwechsel in der Pause.** Stand 2026-11-30 (Branch `feature/chx-filament-change`). Tim: "in the past we kept having problems after loading the new filament and then resuming". Ablauf:
- Der Job druckt mit dem Filament des Lab-Druckers ("PLA NX2 matt 0.8mm", E-Steps 801 aus dem Abzug), dann läuft das Filament aus. Der Monitor misst nichts mehr, der Test meldet P4 "too little movement" (ein P3-Monitor kennt kein noFilament).
- `filament-error.g` pausiert, die Recovery in pause.g scheitert (Ergebnis 2), der Job bleibt pausiert.
- Der Bediener startet `maintenance/change-filament` aus den Pausenknöpfen der CHX-UI (`page: [start, job]`, change-filament:5), also `M98` auf HTTP. Er wählt "Meltingplot PA6 CF HT 0.8mm" und lehnt die Angebote für Düsen- und Materialdaten ab (create-nozzle-file.g:65, create-material-file.g:43). Sonst gilt die Vorgabe wie in DWC (`AnswerMessageBoxes`, 17 Boxen).
- Der Ablauf ist der von DWC: `T0`, `M702`, `M701 S`, `M703` (change-filament:95-144). Beim Laden schiebt der Test das neue Filament am ersten `G4 P250` der Förderschleife nach (load-procedure.g:97). Die E-Steps-Kalibrierung mit `C0` misst 95 % und schreibt `M92 E843` nach `config-auto-esteps-2.85-0.40.g` des neuen Profils. Danach gibt der Ablauf den Job ohne Werkzeug zurück (:149-150).
- Der Bediener setzt mit `M24` fort. resume.g wählt das Werkzeug mit `T R1` (tpost0.g lädt Profil und E-Steps), und der Job läuft bis zum Ende.

Geprüft nach dem Laden, nach dem Resume und am Jobende:
- I1 bis I5;
- Temperaturen von Werkzeug und Heizer (275/160 aus PA6);
- Filamentname;
- `M92 E` 843, `M572` 0.035, `M207` 0.8, `M309`, Fluss- und Geschwindigkeitsfaktor;
- die Konfiguration des Monitors (A0, E5, L25.3, R60:180) und seine Messung an der letzten Fahrt (100 %);
- Wiederherstellungspunkt und Position, `isRetracted`;
- `mfm_recovery_resume_pos`, Rückfallzähler und Unterdrückung;
- keine Meldebox, keine Warnung und kein Fehler im Log, kein Code außerhalb der Nachbildung;
- Verschachtelung auf HTTP höchstens 10.

Nicht geprüft, mit Grund im Test:
- die Spulenbuchung, weil daemon.g und trigger8.g in der Fake-Firmware nicht laufen;
- `M143`, weil nicht nachgebaut;
- NLE, das load-procedure.g:165-169 bei geladenem Job auslässt;
- `filament_max_flow_rate`, siehe die Beobachtungen in `open-findings.md`.

Die Warnung H2 ("Failed to find suitable stack level for flush request", `sbc-link-v8-catalogue.md`, Q12) ist ausgenommen. Sie kam in 4 und in 3 von je 10 Läufen nach dem `M99` von spool/read-catalog.g:32 oder filament-error.g:158.

Dafür baut die Fake-Firmware unter `EmulateMachine` nach RRF 00da63feb nach (`FakeGCodesFilament.cs`, Protokolltests in `FakeFirmwareMachineTests.cs`):
- `M701`/`M702` mit load.g und unload.g;
- `M92 E`, das die Extruderposition nullt;
- `M220`/`M221`, `M572`, `M309`;
- `M591` P3/P4 mit einem Monitor, der der Förderung folgt (`FollowFilamentFeed`, `FeedFilamentByHand`);
- die Makrotiefe je Kanal mit RRFs Grenze 10 (`Configuration.h:243`).

Ergebnis:
- `FilamentChangeInThePauseResumesWithTheNewProfile` ist grün: 10 von 10 Läufen auf 683c6229f mit je 10 bis 11 s und 10 von 10 auf aa8765f73 (mit #292) mit 10 bis 28 s, gemessen unter fremder Last (Load bis 22).
- Zwei Tests sind explizit, mit den Befunden FC1 und FC2 (`open-findings.md`).
- Die Verschachtelung erreicht genau 10 von 10.

Gegenproben, lokal gegen Kopien des Pins:
- ohne den Fix 3cf312c (resume.g:75): Die Prüfung von `mfm_recovery_resume_pos` schlägt fehl (erwartet 13.5, war 12.8).
- mit einem `T-1`/`T0` mehr in end-mfm-calibration.g: "Push(): stack overflow on HTTP", der Ablauf endet nicht. Werkzeug, Meldungen und Log schlagen an.

Drei Szenarien laufen ohne die Wächter, die diese Zeilen an der Maschine schützen:
- tick.g ruft `M98.1` nur im Leerlauf (:36, :48).
- Die `abort` der Homing-Makros laufen nur in "starting".
- Die `M2` laufen nur in der Simulation (start.g:4, prepare.g:13).

Die Türschleife von prepare.g (:43-78) ist seit #299 das Szenario J10 (`J10PrepareDoorLoop.cs`, 6 Fälle): Türen schon geprüft, beide nach der ersten Box geöffnet, eine Tür je Box, nie geöffnet (`M0` und `M99` nach der fünften Statusbox, stop.g aus dem Code), Box mit `M292 P1` abgebrochen, Türen offen gelassen (prepare.g gibt nach 12 × `G4 S1` mit `M0` auf, wait-closed.g wartet in stop.g). Eine Tür öffnet der Test wie die Maschine: Eingang, Trigger 4, ein Durchlauf der Türzeilen von daemon.g auf dem Kanal Daemon, Trigger 3. DSF verhält sich in allen Fällen wie RRF. CHX-Befund DC1: `M292 P1` auf einer Türbox (S2 ohne Abbruchknopf, aus Konsole oder Makro) beendet nur das Makro der Box, der Aufrufer läuft weiter, als wäre die Prüfung bestanden. Die Fake-Firmware gibt seitdem wie RRF die Bewegungssperre bei einer blockierenden Box frei (`GCodes7.cpp:110-113`).

M-6 geht als Unit-Szenario nicht ohne größere Nachbildung. Es fehlen:
- `M92` (`FakeFirmwareMachine.cs:37-41`);
- `M591`;
- ein Filamentmonitor, der aus der Förderung die Radposition `sensors.filamentMonitors[0].position`, `lastPercentage` und `avgPercentage` bildet und selbst P=4 meldet. Der Wächter von daemon.g (:341-363) rechnet mit der Radposition.

Stand 2026-11-30: Seit J9 sind `M92 E`, `M591` und ein Monitor, der der Förderung folgt, da. Es fehlen noch die eigene P=4-Meldung des Monitors und daemon.g (`FakeGCodes.cs:603`).

Die Abschnitte B und D von M-6 decken J5 und J2 mit vom Test gesetzten Prozentwerten ab.

**U3 Invarianten als Orakel.** Nach jedem Schritt eines Szenarios prüft ein gemeinsamer Helfer:
- I1: Meldet RRF "processing", ist der Job in DSF nicht pausiert und sendet innerhalb einer Frist weiter Codes. (ST1)
- I2: Nach einer Frist ist DSF genau dann pausiert, wenn RRF pausiert ist. (ST1)
- I3: Ein Job endet erst, wenn jeder Code der Datei nach der letzten Rückspulung bei RRF angekommen ist. (ST2)
- I4: Keine `TaskCanceledException` oder `OperationCanceledException` im Log außer für absichtlich abgebrochene Codes. (Journal von ST1)
- I5: Am Ende ist jeder Kanal frei, kein Makro offen, keine Anfrage hängt.

Stand 2026-11-30: Helfer `src/UnitTests/FakeFirmware/JobInvariants.cs`. `JobInvariants.Attach(host)` hängt einen Log-Rekorder an DSF, `AssertStepAsync` prüft nach einem Schritt I1, I2 und I4, `AssertEndAsync(jobFile)` nach einem normal beendeten Job I3, I4 und I5, `AssertEndAsync()` ohne Job oder nach Abbruch, `AssertEndWithJobPausedAsync` mit pausiertem Job, `ExpectCancelled` erklärt einen gewollten Abbruch für I4; die `Check…`-Varianten geben die Verletzungen zurück. Tests des Helfers in `JobInvariantsTests.cs` (jede Invariante schlägt an einer gebauten Verletzung an). Angewandt in `FakeFirmwarePrintingTests.cs` (U1), `Codes/FilamentErrorPauseResume.cs`, `MacroResumeBeforeM99.cs`, `PauseWhileWaitingForResume.cs` und `FeedHoldResume.cs`. Gegenprobe lokal, nicht eingecheckt: Ohne den ST1-Fix (`MCodeHandler.cs:1479-1480`) schlagen in `FilamentErrorPauseResume` I1, I2 und I4 an, ohne den ST2-Fix (`JobProcessor.cs:726`) in `PauseWhileWaitingForResume` I3. Abgrenzungen: Für I2 gilt RRF in `paused` und `resuming` als pausiert, in `pausing` nicht, weil RRF `PrintPaused` erst nach `pause.g` meldet (`GCodes4.cpp:584-611`, `:2033-2042`). Ohne `FakeFirmware.EmulatePrinting` lehnt I2 die Status `held` und `resuming` ab (auch ein Feed Hold meldet sie, `RepRap.cpp:1975-1978`), und I1 sieht dort nur den Status, den der Test setzt. I4 ordnet erklärte Abbrüche nach Text zu, weil `PipelineStackItem.cs:87` den Code nicht nennt. Für U11 (Jobdatei mit `if`, `echo`, `set`) zählt I3 Meta-Befehle nicht mehr mit, DSF führt sie selbst aus (`KeywordHandler.cs`, `CodeFile.cs:504-651`); ein G/M/T-Code in einem `if`/`elif`/`else`/`while`-Block ab der letzten Rückspulung wird weiter abgelehnt, weil nur die Bedingung entscheidet, ob DSF ihn sendet (`CodeFile.cs:504`, `CodeBlock.cs:78`). Vorher lehnte I3 jede Jobdatei mit Meta-Befehl ab.

**U4 Abläufe als Referenzdateien (der eigentliche Gefrierschritt, erst in Phase 4).** Jedes Szenario schreibt einen normierten Ablauf: je Kanal die Codes, die RRF erhalten hat, in Reihenfolge, die Zustandswechsel des Jobs in DSF, Warnungen und Fehler. Keine Zeiten, keine Reihenfolge zwischen Kanälen. Der Test vergleicht mit einer eingecheckten Datei (z. B. `src/UnitTests/Codes/ChxJobPatterns/*.trace`). Eine Abweichung lässt den Test mit Diff fehlschlagen. Gewollte Änderungen werden mit einer Umgebungsvariable neu geschrieben und im PR begründet. Damit zeigt jeder Upstream-Sync, der das Jobverhalten ändert, das im Diff des Sync-PRs, auch wenn keine Invariante verletzt ist.

**U5 Kontextmatrix für Codes mit Executed-Handler.** `MCodeHandler.CodeExecutedAsync` (`MCodeHandler.cs:1467-1606`) hat heute Fälle für `M0`, `M1`, `M24`, `M32`, `M37`, `M121`, `M122`, `M260`, `M261`, `M409`, `M596` und `M606`. Jeder davon läuft generiert (`TestCaseSource`) in jedem Ursprung (HTTP, Makro, Makro mit `M99` direkt danach, verschachteltes Makro mit `M99`, Event-Makro, Trigger, Daemon, Jobdatei) und mit jeder Verschachtelung (keine, Abort der Datei während des Handlers, gemeldete Pause während des Handlers, gehaltener Update-Zyklus über `HoldObjectModelReplies`). Erwartet: Die Wirkung des Handlers tritt ein, oder der Code schlägt sichtbar fehl, nie "RRF hat es getan, DSF still nicht". ST1 ist hier `M24` × "Makro mit `M99`" × "Update gehalten", ST2 `M24` × HTTP × "Pause während des Handlers". Die gehaltene Verschachtelung ist nötig: Ohne sie kann das Timing den Fehler verdecken (`MacroResumeBeforeM99.cs`, Klassenkommentar). Stand 2026-11-30: umgesetzt als `src/UnitTests/Codes/ExecutedContextMatrix.cs` (Branch `feature/executed-context-matrix`), 12 Codes × 8 Ursprünge × 4 Verschachtelungen = 384 Zellen, jede mit `FakeFirmware.EmulatePrinting` und am Ende mit I1 bis I5. Ein Wrapper um den M-Code-Handler hält die Executed-Stufe des Codes, bis DSF den Abort oder die Pause der Verschachtelung verarbeitet hat. Der Abort ist `AbortAllFiles` des Ursprungskanals (beim Makro mit `M99` das `M99` selbst), die Pause ein `M25` von Telnet, danach geht der Job mit `M24` weiter. 279 Zellen bestehen (295 vor dem Nachtrag zu TK3). 61 sind mit Begründung ausgelassen, je mit der RRF- oder DSF-Zeile im Test: HTTP hat beim Abort keine Datei, `M606 S1` außerhalb von File ist eine Warnung, `M24` aus der Jobdatei, `M0`/`M1` haben den Druck beendet, bevor Pause oder Abort kommen. 44 sind `[Explicit]` mit Befund: TK3 (16, `M260`/`M261` mit `M99` danach, scheitern zufällig, seit 2026-11-30 abends), TK4 (4 Zellen, `M37` in der Jobdatei), CM1 (14, `M32`/`M37` mit Pause vor dem Handler), CM2 (1, verkettendes `M32` aus der Jobdatei mit Pause), CM3 (9, `M596` im Makro mit `M99` oder Abort). CM4 (RRF: verkettendes `M32` läuft im Stillstand doppelt) zeigt sich nur im Log. Die Befunde stehen in `open-findings.md`, Abschnitt "Found by the context matrix". ST1 ist die Zelle `M24_MacroM99_UpdateHeld`, ST2 `M24_Http_PauseReported`. Gegenprobe lokal, nicht eingecheckt: Ohne den ST1-Fix (`MCodeHandler.cs:1479-1480`) schlagen 12 `M24`-Zellen fehl, ohne den ST2-Fix (`JobProcessor.cs:726`) 7. Die Matrix läuft in etwa 26 s, 10 Läufe in Folge waren grün. Dafür bildet die Fake-Firmware jetzt `M0`/`M1`/`M2` (Abbruch eines pausierten Drucks mit `cancel.g` oder `stop.g`, Ende aus der Jobdatei) und `M37 P` (Simulation) nach, mit Protokolltests in `FakeFirmwarePrintingTests.cs`.

**U6 Stolperdraht für Token.** Ein Test liest den Quelltext von `Codes/Handlers/*.cs` (`CodeExecutedAsync`), `Codes/Pipelines/Executed.cs`, `Files/JobProcessor.cs` und `Files/MacroFile.cs` und listet jedes `await` mit Token und jeden Zugriff auf eine Token-Quelle. Die Liste ist eingecheckt, je Eintrag mit "wessen Token, wer bricht ihn ab, warum unkritisch". Ein neuer oder geänderter Eintrag lässt den Test fehlschlagen, bis jemand ihn einordnet. Die Einordnung der heutigen Einträge ist Arbeit von Phase 2 und kann Fehler finden, verbindlich wird die Liste in Phase 4. Der Test entscheidet nichts, er erzwingt den Blick. ae85dd5b5 hätte ihn ausgelöst. Stand 2026-11-30: Test, Scanner und Liste sind da (`src/UnitTests/Codes/CancellationTokenInventory.cs`, `.md`, 122 Stellen eingeordnet). Der Test ist `[Explicit]`, bis die Liste in Phase 4 verbindlich wird. Befunde TK1 (`M121` mit `M99` danach, nur Fehlereintrag und übersprungener Abgleich, da DSF `inputs[].active` nicht mehr liest), TK2 (`M32` aus einem Makro außerhalb von File/File2), TK3 (`M260`/`M261` mit `V`) und TK4 (`M37 P` in einer Jobdatei) in `open-findings.md`, Repros für TK1 und TK2 in `TokenLifetimeFindings.cs`, beide behoben, die Repros laufen in CI. Die CHX nutzt keinen dieser Codes.

**U7 Fuzz des Joblebenszyklus.** Zufällige Folgen aus `M25`, `M24`, `M226`, `M0` aus HTTP, Makro und Event, `M99` und `abort` im Makro, gehaltenem Update und Link-Reset gegen U1, geprüft mit U3. Seed und Umfang wie bei den bestehenden Fuzz-Tests (`.github/workflows/unit-tests.yml`: PR mit Seed 1 und 5000 Eingaben, wöchentlich neuer Seed). ST2 wurde nur durch Lesen des Codes gefunden, der Fuzz soll solche Fenster finden, an die niemand gedacht hat.

**U8 Regel für Upstream-Syncs.** Im Sync-PR für jeden Upstream-Commit in `Files/`, `Codes/` oder `Link/Channel/` eine Zeile: Commit, betroffene Muster J1-J8, Test, der die Änderung im Ursprung der CHX ausführt. Geänderte Referenzdateien aus U4 werden dort begründet. `FeedHoldResume` hätte so `M24` aus einem Makro mit `M99` gebraucht. Die Tabelle erzeugt `src/LabPrinterTests/upstream-sync-table.py` auf dem Merge-Commit des Syncs, mit den Jobcodes und Namen aus dem Diff jedes Commits als Stichworten. Muster und Test füllt aus, wer den Sync macht. Für ae85dd5b5 liefert es die Stichworte `M24, Pause, Resume, await`.

**U9 Gegenprobe jedes Szenarios.** Wie bisher bei Fixes: Jeder neue Szenariotest muss gegen den Stand mit dem Fehler fehlschlagen, für ST1 und ST2 gegen v3.7.1-rc.1+mp.1.

**U11 M-5 virtuell (D3).** Die Jobdatei von M-5 (`src/LabPrinterTests/mfm-recovery-job.py`) läuft als Sequenz gegen die Fake-Firmware, mit den echten `start.g`, `filament-error.g`, `pause.g`, `mfm-recovery.g`, `resume.g`, `print_end` und `stop.g` aus dem Pin (K2), den Filamentfehlern aus den `M957` der Datei und einem Filamentmonitor, dessen Messwerte der Test setzt. Erwartet wie auf der Maschine am 2026-11-28 (`lab-test-plan.md`, Abschnitt 14): je Fehler processing, pausing, resuming, processing, "Aborted macro file filament-error.g" nach `M24` und `M99`, Rückfallzähler 1 beim zweiten Fehler, Jobende mit `stop.g`, dazu I1 bis I5. Gegenprobe gegen v3.7.1-rc.1+mp.1 (U9): Der Job bleibt nach dem ersten Fehler pausiert. Läuft in CI bei jedem PR, damit R3 auch ohne Maschine greift. Braucht U1, U3, den Auswerter aus U10 und den Objektmodell-Abzug, deshalb am Anfang von Phase 2. Stand 2026-11-30: umgesetzt als `src/UnitTests/Chx/MfmRecoveryJobVirtual.cs` (Branch `feature/m5-virtual`). Der Test lädt den Abzug, setzt die drei Fallen darin selbst (Wochentest fällig, Filamentprofil "PLA NX2 matt" nicht im Pin, `tools[0].isRetracted` true) und lässt die Jobdatei mit den echten Makros laufen. Geprüft: je Fehler `filament-error.g` auf Autopause, pausing, `pause.g` mit `mfm-recovery.g`, paused, `PrintPaused` an der ersten Fahrt nach dem `M957`, resuming, `resume.g`, processing; zweimal `M24` auf Autopause und "Aborted macro file filament-error.g"; Rückfallzähler 0 und 1, 48 mm Filament zwischen erstem Resume und zweitem Fehler; Jobende mit `print_end` und `stop.g`, Endlage und Werkzeugzustand wie im Abzug nach M-5; keine Meldebox, kein Fehler im Log, kein Code außerhalb der Nachbildung. Dazu die Invarianten aus U3: I1, I2 und I4 nach jeder Pause (das `M24` von `filament-error.g` wartet, bis der Test geprüft hat) und nach jedem Resume, I3 bis I5 am Jobende. "paused" steht im Ablauf zwischen pausing und resuming (RRF meldet es von `GCodes4.cpp:594` bis zum `M24`, `GCodes2.cpp:1271`, `RepRap.cpp:1979`); die Beschreibung oben und `lab-test-plan.md` Abschnitt 14 haben es nicht, weil das Modell dort einmal pro Sekunde gelesen wurde und Pause und `resume.g` in dieselbe Sekunde fielen (14:41:06). Gegenprobe (U9) mit lokal entferntem ST1-Fix (`MCodeHandler.cs:1479-1480`) statt gegen v3.7.1-rc.1+mp.1: 5 von 5 Läufen schlagen fehl, der Job bleibt nach dem ersten Fehler pausiert ("Failed to process code in stage Executed", TaskCanceledException), wie im Journal des Lab-Laufs. Es schlagen I1, I2 und I4 nach dem Schritt "resumed after filament error 1" an, der Schritt nach der Pause davor besteht.

**U10 Makro-Smoke mit den echten CHX-Makros.** Jede Makrodatei aus dem Pin (K1) läuft einmal gegen die Fake-Firmware, mit einem Objektmodell-Abzug des Lab-Druckers (`M409` mit allen Schlüsseln) als Ausgangszustand. Blockierende Meldeboxen beantwortet der Test, Fahrten nimmt die Fake-Firmware an. Geprüft wird nur DSF, nicht die Logik der CHX: kein Absturz, kein Hängen über eine Frist, alle Kanäle danach frei, keine unbehandelte Exception (I4, I5). Voraussetzung: der Ausdrucksauswerter der Fake-Firmware. Stand 2026-11-30 folgt er RRFs `ExpressionParser` (Pin 00da63feb) mit allen Funktionen, Array-Literalen, Indizes und indizierter Zuweisung über `SetVariable`; von den 4527 Ausdrücken des Pins parsen 4524 (vorher 4050, `UnitTests.Chx.ChxExpressionCoverage`, explizit). Die drei übrigen sind RRFs eigenes Verhalten beim reinen Parsen (`find` mit `take`, `ExpressionParser.cpp:1701-1726`). Lücken mit Fehler "FakeFirmware: ": `datetime()`, Objekte in Variablen. `input` liefert wie RRF den Wert des `M292`, der den Kanal freigegeben hat, und ist vor der ersten Box `null` (`GCodeBuffer.cpp:1405-1424`, `ExpressionParser.cpp:1884-1893`, `GCodeBuffer.h:397`); die Antworten gibt `FakeFirmwareHost.AnswerMessageBoxes` (Phase 1). `iterations`, `line`, `fileexists` und `fileread` setzt DSF selbst ein, sie erreichen die Firmware nicht. Ein Makro mit einem Konstrukt, das er nicht kann, zählt als Lücke der Fake-Firmware und erscheint in der Ausgabe, nicht als bestanden. Für die Treue des Auswerters bietet sich ein Differenztest gegen RRFs `ExpressionParser` in einem Host-Harness an, wie `LinkRecovery.PortMatchesRealFirmware` für den Link. Stand 2026-11-30: umgesetzt als `src/UnitTests/Chx/ChxMacroSmoke.cs` mit `ChxMacroSmokeRunner.cs` und `ChxMacroStarts.cs` (Branch `feature/chx-macro-smoke`). Jede der 153 Dateien unter `sys/` und `macros/` des Pins 813c5b1 läuft auf einem eigenen Host gegen die Fake-Firmware (`EmulatePrinting`, `EmulateMachine`), vom Abzug des Lab-Druckers aus (`ChxConfig.LabPrinterStartModel`), mit Antworten auf Meldeboxen wie DWC und 10 s Frist. Jede Datei startet so, wie der Drucker sie startet, je Art mit Beleg in RRF, DSF oder DWC (`ChxMacroStarts.cs`): DWC-Makros mit `M98` auf HTTP (`MacroList.vue:298`), aufgerufene Makros mit den literalen Parametern ihres ersten Aufrufs, Trigger, Events, `G28`, Werkzeugwechsel mit `T`, `G32`, `G29`, `M240`, ein Job mit `M32`, `M25`, `M24` und `M0` für `start.g`, `pause.g`, `resume.g`, `cancel.g` und `stop.g`, dazu `config.g`, `dsf-config.g`, `daemon.g` und `resurrect-prologue.g`. Ergebnis (drei Läufe allein und einer zusammen mit den übrigen Chx-Tests gleich): Passed 138, davon 13 mit einem Makrofehler als erstem Fehler (10 an der Sondenkalibrierung in `sys/generated`, die nicht im Abzug ist, 2 an `M550` wegen des Hostnamens der Testmaschine, 1 an `stop-heater.g` ohne Parameter); FakeGap 12; ChxWaits 1 (`load-filament` wartet in `load-procedure.g:97` auf den Filamentmonitor, gewollt); DsfFailure 2 (`set-nozzle-diameter` und `set-filament-diameter`, beide MS2). Seit dem MS2-Fix (#291) sind beide Passed: Passed 140, FakeGap 12, ChxWaits 1, DsfFailure 0, und die Hinweise auf späte Löschungen im Bericht fallen weg. Lücken der Fake-Firmware nach Zahl der Dateien, deren Klasse sie bestimmen: `G1 H2`/`H3` 8, Extrusion ohne Werkzeug 1 (`mfm-recovery.g`), `M702` 1, Statustext der Events `driver_error` und `driver_warning` je 1. Nachgebaut für U10: `G28` ruft `homeall.g`, wenn alle sichtbaren Achsen referenziert werden (`Kinematics.cpp:176-208`), und `M116` ohne Parameter (`GCodes2.cpp:2186-2220`, vorher 7 Dateien). Befunde in `open-findings.md`, Abschnitt "Found by the CHX macro smoke run": MS1 (Upstream, niedrig, `M98` in einen fehlenden Ordner loggt einen Fehler mit Stacktrace), MS2 (Upstream seit 363e87439, hoch: endet ein Makro mit `M99`, nachdem DSF es bis zum Ende gelesen hat, löscht DSF seine Variablen im Rahmen des Aufrufers, `set-nozzle-diameter` verliert so `var.tool` vor der Zeile, die die Temperatur zum Füllen der Düse setzt; behoben in #291), CS1 (CHX, `sleep.g` läuft seit RRF 3.5 nie). Die Klassen aller Dateien stehen in `ChxMacroSmoke.expected.txt`. Der Test schlägt bei jeder Abweichung fehl und schreibt die Liste mit `DSF_CHX_SMOKE_UPDATE=1` neu, so zeigt ein Pin-Wechsel oder eine DSF-Änderung sich im Diff. Für MS2 verfolgt der Test die Rahmen je Kanal wie RRF; eine Löschung, die im aktuellen Rahmen keine Variable ihres Namens findet, ist verirrt. Die Variablen eines vorzeitig beendeten Makros gelten als spät gelöscht, wenn jede nach dem Rücksprung verirrt ankam oder der Aufrufer sie hatte und danach mit "unknown variable" an ihr scheiterte; so hängt das Ergebnis nicht von der Reihenfolge ab, in der DSF die Löschungen und die eigenen des Aufrufers schickt. Eine späte Löschung zählt als DSF-Fehler, wenn der Aufrufer beim Rücksprung eine Variable gleichen Namens hatte; ohne gleichen Namen steht sie nur als Hinweis im Bericht, weil sie von Lauf zu Lauf fehlen kann (`scan-contact.g` allein gestartet). Laufzeit 75 bis 85 s für alle Dateien (unter Coverage etwa 100 s mit Build), deshalb nicht geteilt; der Test läuft in CI mit der Suite. Stand 2026-11-30 mit der Nachbildung aus J9 (`M701`/`M702`, `M92 E`, `M220`/`M221`, `M572`, `M309`, `M591`): Passed 140, FakeGap 11, ChxWaits 2, DsfFailure 0. Die Lücke `M702` ist weg. `change-filament` wartet jetzt wie `load-filament` in `load-procedure.g:97` auf den Filamentmonitor (ChxWaits). Passed mit einem Makrofehler als erstem Fehler sind jetzt 14: neu ist `end-mfm-calibration.g`, das ohne die Parameter D und E seiner Aufrufer an `M591 D{param.D}` (:25) mit "unknown parameter 'D'" stoppt, wie `stop-heater.g`.

### Ebene 2: Lab-Drucker

**L1 Neuer Block "Joblebenszyklus" (JL) ohne Bewegung und ohne Heizen.** Belegte Grundlagen:
- Mit `M23`, `M26` und `M24` startet RRF den Job nicht von vorn und ruft kein `start.g` auf (`GCodes2.cpp:1305`, `GCodes.cpp:4084-4088`).
- Ohne referenzierte Achsen ruft RRF weder `pause.g` noch `resume.g` auf (`GCodes4.cpp:558-566`, `GCodes2.cpp:1273`). Das `pause.g` der CHX würde zurückziehen und das Portal fahren (`pause.g:4-8`, `:22`). Nach einem Side-Load sind die Achsen nicht referenziert, weil der Runner `M999` sendet (`lab-test-plan.md:167`). Der Test prüft vorher, dass keine Achse referenziert ist, und überspringt sonst.
- Der Netto-Vorschub-Wächter von `daemon.g` rechnet nur ab einer Schicht und nach 3 mm Extrusion (`daemon.g:341`, `:352`). Die Testdatei hat weder Schichten noch Extrusion.

Testdatei: nur `G4`, `echo` und `set global.labJobLine = N`, Kommentare, wie bei `JobSimulation`. Fälle:
- JL-1 Pause mit `M25` aus einem Testmakro (J1), Fortsetzen mit `M24` über HTTP (J7).
- JL-2 Pause mit `M25` über HTTP, Fortsetzen mit einem Testmakro `M24` / `M99` (J2, ST1).
- JL-3 Pause mit `M226` in der Jobdatei, Fortsetzen wie JL-2.
- JL-4 `M25` über HTTP direkt nach `M24` (Fenster von ST2). Nur die Invarianten zählen, ob das Fenster getroffen wurde, wird protokolliert. Laut ST4 lässt sich ST2 ohne ST1 auf der Hardware nicht provozieren.

Prüfung: I1 bis I5 über `M409` (`state.status`, `job.filePosition`, `global.labJobLine`) und das Journal (keine `TaskCanceledException`, "Finished job file" erst nach der letzten Zeile).

Offen vor dem Bau: Das reguläre Jobende ruft `stop.g` auf, und das CHX-`stop.g` ruft `print/finish.g` mit Fahrten auf (`stop.g:9`, `cancel.g:6`, `JobSimulation.cs:24-26`). Ein Jobende ohne `stop.g` und `cancel.g` muss erst im RRF- und DSF-Code belegt und einmal mit Tim vor Ort gezeigt werden. Kandidat ist `abort` in der Jobdatei.

Aus dem Code belegt (2026-11-30, DSF `v3.7-dev` bce9fa841, RRF 00da63feb), auf der Maschine noch nicht gezeigt:
- DSF: `abort` ruft `LinkInterface.AbortAllAsync` für den Kanal des Codes auf (`Codes/Handlers/KeywordHandler.cs:168-171`). Auf dem Kanal File bricht `Processor.AbortAllFilesAsync` den Job ab (`Link/Channel/Processor.cs:1009-1015`, `JobProcessor.Abort` setzt `IsAborted`, `Files/JobProcessor.cs:1043-1063`). Der Job endet mit "Aborted job file" und meldet RRF `PrintStopped` mit `PrintStoppedReason.Abort` (`Files/JobProcessor.cs:850-853`).
- RRF: `PrintStopped` mit `abort` setzt `printAborted` und verwirft die gepufferten Codes von File und File2 (`src/SBC/SbcInterface.cpp:570-580`). `GCodes::Spin` ruft dann `StopPrint(nullptr, StopPrintReason::abort)` (`src/GCodes/GCodes.cpp:574-578`). `StopPrint` schaltet bei `abort` alle Heizungen aus (`GCodes.cpp:5072-5074`) und setzt den Zustand für `stop.g` nur bei `normalCompletion` (`GCodes.cpp:5110-5120`, `stop.g` in `GCodes4.cpp:836-848`). `cancel.g` ruft nur `M0`/`M1` auf (`GCodes2.cpp:854`).
- Folge für JL: `abort` am Ende der Testdatei beendet den Job ohne `stop.g` und `cancel.g`, also ohne Fahrten. Nebenwirkung: Alle Heizungen gehen aus. JL heizt nicht, die Nebenwirkung ist dort ohne Belang, sie gehört aber in die Beschreibung des Tests.

**L2 Gegenprobe auf der Maschine.** JL zuerst mit DSF v3.7.1-rc.1+mp.1 als Side-Load: JL-2 muss fehlschlagen. Erst dann zählt ein Bestehen auf dem neuen Stand. Vor dem Side-Load das Image prüfen (Gefahr H1, Side-Load älterer DLLs auf ein neueres Image).

**L3 Die Fake-Firmware an der Maschine messen.** JL schreibt denselben normierten Ablauf wie U4. Weichen Maschine und Fake-Firmware im selben Szenario ab, ist das ein Befund gegen die Fake-Firmware. So bleibt U1 ehrlich.

**L4 Inventar abgleichen.** Der Runner liest vor dem Lauf die Makros unter `0:/sys` und `0:/macros` des Druckers und vergleicht die Zeilen mit Jobsteuerung (`M24`, `M25`, `M226`, `M0`, `M1`, `M2`, `M957`, `M98.1`, `abort`, `M99` hinter einer davon) mit dem Inventar aus Abschnitt 3. Ein neues Muster erscheint in der Auswertung als "ungeprüftes Muster", ohne den Lauf scheitern zu lassen. chx350-config ändert sich oft, so fällt eine neue Verwendung auf, bevor sie im Feld auf DSF trifft. Mit K5 wird daraus ein Abgleich der ganzen Dateien gegen den Pin.

**L5 (M-6) Druck mit zu wenig Förderung: einmal Fehlalarm mit Auto-Resume, einmal echter Fehler mit Pause.** Stufe 4, Tim vor Ort. Ein echter Druck mit Filament, in dem die Filamentüberwachung der CHX mehrfach "zu wenig Bewegung" erkennt, wie bei falsch eingestellten E-Steps. Er läuft durch J1, J2, J3, J5 und J7 in einem Druck und prüft, dass DSF dabei weder hängen bleibt noch den Job verliert.

Was die CHX dabei tut, nach dem Code im Pin:
- Zwei Erkenner. Der Filamentmonitor selbst meldet P=4, wenn ein 5-mm-Abschnitt von Druckbewegungen unter 60 % des Befohlenen liegt (`sys/overrides/machine-override:8`, `M591 … R60:180 E5`; wiki Gcodes.md:7820-7822). Der Wächter in `daemon.g` vergleicht alle 3 mm Rad und Befehl und löst unter `global.mfm_feed_min_ratio` (Standard 0,4, `globals.g:482`, einstellbar laut `global-override.g:41`) mit `M957` aus (`daemon.g:341-360`). Er rechnet nur, wenn `job.layer` nicht null ist (`daemon.g:341`). Die Testdatei trägt deshalb `;LAYER:n`-Kommentare: DSF leitet Kommentare mit "LAYER" an RRF weiter (`Settings.cs:273`, `Commands/Generic/Code.cs:206`), RRF setzt daraus die Schicht (`GCodes3.cpp:1320-1328`).
- Recovery. `filament-error.g` pausiert mit `M25`. `pause.g` führt noch im Zustand "pausing" `mfm-recovery.g` aus (`pause.g:38-44`): 40 mm Testextrusion, Urteil "Fehlalarm" bei `avgPercentage` und `lastPercentage` über 50 %, sonst "echter Fehler" (`mfm-recovery.g:38-64`). Bei Fehlalarm setzt `filament-error.g` mit `M24` und `M99` fort (`:160-165`, ST1), sonst bleibt der Druck pausiert und meldet sich mit `M291` (`:148-158`).
- E-Steps. `pause.g` wählt das Werkzeug mit `T R1 P0`, also ohne Werkzeugwechselmakros (`pause.g:40`). Falsche E-Steps aus dem Job gelten deshalb auch während der Testextrusion. `resume.g` wählt mit `T R1` neu, das lädt die E-Steps aus der Filamentkonfiguration (`resume.g:7-10`, `:19`). Jedes Fortsetzen "repariert" also den Fehler, der Rest des Abschnitts läuft korrekt.

Hebel: `M92 E` in der Jobdatei, als Faktor f auf die E-Steps nach `T0`. Der Ausgangswert steht in einem Global, weil hinter einem Pausenpunkt keine lokale Variable des Jobs mehr gelten darf (`mfm-recovery-job.py:12`). Ablauf, Hülle wie M-5 (alle Fahrten G53 auf Z 150 in X 800-840, Y 20-60, T0 auf 220/160 °C, ohne print_start und print/prepare.g, `lab-test-plan.md:344`):

| Abschnitt | Job | Erwartung nach dem Code |
|---|---|---|
| A | normal, mindestens 10 mm Filament | Monitor kalibriert und vergleicht |
| B Fehlalarm | `set global.mfm_feed_min_ratio = 0.7`, `M92 E` mit f = 0,65 | Wächter meldet etwa 65 % (unter 0,7), Monitor bleibt knapp über 60 % (meldet er doch, ist der Weg derselbe). Recovery misst etwa 65 % über 50 %, "auto-recovery OK", `M24` + `M99`, "Aborted macro file filament-error.g", Job läuft weiter |
| C | `set global.mfm_feed_min_ratio = 0.4`, normal, mindestens 60 mm Filament (über 30 s, damit die Unterdrückung nach der Recovery endet, `resume.g:68-69`) | keine Meldung |
| D echter Fehler | `M92 E` mit f = 0,30 | Wächter (30 % unter 0,4) und Monitor (unter 60 %) melden, mehrfach. Recovery misst etwa 30 %, "auto-recovery FAILED … real issue", Druck bleibt in RRF und DSF pausiert (I2). Weitere Meldungen in der Pause beendet `filament-error.g` ohne neue Pause (`:111-114`, Text nur mit `global.debug`). Tim setzt über DWC oder Panel fort (J7) |
| E | normal, Slicer-Endcode mit `print_end` | "job end reached", `stop.g` |

- Rückfallbremse: `M92` setzt die Extruderposition auf 0 (`resume.g:8-10`). Die 50-mm-Prüfung von `filament-error.g:124-127` zählt D deshalb wahrscheinlich als Rückfall 1. Das ändert das Ergebnis nicht, solange der Zähler unter 2 bleibt (`:129`), wird aber im ersten Lauf bestätigt, nicht angenommen.
- Flow-Bias: Der Detektor schlägt erst nach 600 s gleichbleibender Abweichung vor (`mfm-flow-bias.g:26`), eine Pause setzt den Mittelwert zurück (`:4-5`). B und D bleiben weit darunter.
- Bestanden: Erwartungen der Tabelle, I1 bis I5, keine `TaskCanceledException`, nach dem Job `global.mfm_feed_min_ratio` wieder 0,4 und `move.extruders[0].stepsPerMm` gleich dem Ausgangswert.
- Rückbau bei Abbruch: `global.mfm_feed_min_ratio` von Hand auf 0,4 (oder `M999`, dann setzt `globals.g` es neu), E-Steps durch Neuwahl von T0 (`M703`).
- ST1 zeigt sich in B (Auto-Resume bleibt stehen). Eine Gegenprobe auf mp.1 ist nicht nötig, der Feldfall vom 2026-11-27 hat ST1 dort gezeigt.
- Variante "Filament schwankt", erst nach einem bestandenen Lauf von A bis E festzulegen: f abwechselnd 1,0 und 0,55 je 5 mm. Nach dem Code meldet der Monitor die 55-%-Abschnitte, jede Recovery urteilt Fehlalarm, und spätestens der zweite Rückfall bleibt pausiert (Rückfallbremse, `filament-error.g:129-136`). Die Abstände zu den Schwellen 50 % und 60 % sind nur 5 %, deshalb ist das Urteil im ersten Lauf zu beobachten, nicht vorherzusagen.
- Generator: `src/LabPrinterTests/mfm-esteps-job.py`, aufgebaut auf `mfm-recovery-job.py` (M-5).
- Unit-Gegenstück: dasselbe Szenario in U2 mit den echten `filament-error.g`, `pause.g` und `mfm-recovery.g` aus dem Pin, `sensors.filamentMonitors[0]` vom Test gesetzt. Braucht U1 und den Auswerter aus U10.

**L6 (M-7) NLE-Kalibrierung als Lasttest.** Stufe 4, Tim vor Ort. `macros/meltingplot/calibration/nle` war in der Vergangenheit ein guter Test, weil es viel von DSF und RRF verlangt: 551 Zeilen, 7 `while`-Schleifen, 187 Variablenzugriffe, 21 `M98` in verschachtelte Makros, 23 `M400`, 18 `G4`, 14 Lesezugriffe auf `sensors.filamentMonitors`, 10 `M591`, Schreiben der Ergebnisdatei mit `echo >`, das DSF selbst ausführt (`KeywordHandler.cs:149-151`), dazu dauernde Bewegung von X auf Z 200 mit Extrusion (`nle:175`). Laut Kopf 10 bis 20 min (`nle:3`).
- Aufruf `M98 P"0:/macros/meltingplot/calibration/nle" T0 Q1`: T0 überspringt die Werkzeugfrage, Q1 die Meldeboxen (`nle:19-21`). Vorbedingungen der Datei: kein Job, Automatikmodus (`:41-55`), alle Achsen referenziert (`:175`), Filament geladen.
- Die Datei überschreibt `filaments/<Name>/config-auto-nle-<Schlüssel>.g` (`nle:509-515`). Vorher sichern und danach zurückspielen oder das neue Ergebnis übernehmen, Tim entscheidet je Lauf.
- Bestanden: kein Fehlercode in `global.result` (1 bis 4 und 12 bis 17 laut `nle`), Ergebnisdatei mit `M592 D0 A… B… L0.2`, Journal ohne Fehler von DSF, ohne `TaskCanceledException` und ohne "Out-of-order reply", danach alle Kanäle frei.
- Laufzeit und Journal gegen das vorige Release vergleichen: Eine deutlich längere Laufzeit ist ein Hinweis auf eine Regression in DSF, auch wenn alles besteht.
- Unit-Gegenstück: `nle` ist der größte Brocken für U10.

### Ebene 3: Release-Gate

**R1 Geprüfter Baum gleich getaggter Baum.** `run-lab-tests.py` schreibt den Baum-Hash des geprüften DSF (`git rev-parse HEAD^{tree}`) ins Protokoll. Vor jedem Tag zeigt ein kleines Skript `git diff --stat <Baum des letzten bestandenen Laufs> <Tag-Kandidat> -- src/` ohne Tests und Doku. Hat sich Laufzeitcode geändert, läuft R2 auf dem Kandidaten, oder Tim trägt die Ausnahme in Abschnitt 14 ein, mit dem Risiko im Klartext (z. B. "M24-Pfad geändert, JL nicht gelaufen").
Umgesetzt in Phase 0: Der Runner zeigt in der Auswertung den Baum des geprüften DSF (bei `--side-load` `HEAD^{tree}`, sonst den Baum des Tags der DSF-Version des Images) und schreibt ihn nach `run.json`. Ein bestandener Lauf trägt ihn in Abschnitt 14 als `DSF-Baum (R2): <Baum>` ein, ein bestandenes M-5 als `DSF-Baum (R3): <Baum>`. `src/LabPrinterTests/release-gate.py [<Kandidat>]` vergleicht den Kandidaten mit der letzten Zeile jeder Art: für R2 `src/` ohne `src/UnitTests`, `src/LabPrinterTests` und Markdown, wobei eine reine Änderung von `<Version>` in `src/Directory.Build.props` nicht zählt, für R3 die Dateien des Jobpfads unten. `MCodeHandler.cs` zählt dabei ganz, weil sich die Jobcodes im Diff nicht sicher abgrenzen lassen. Eine Ausnahme ist ein Eintrag mit `Ausnahme (R1): <Baum des Kandidaten>` und dem Risiko. Exit-Code 1, solange eine Prüfung offen ist und keine Ausnahme vorliegt. Ausgangsbäume als Nachtrag in Abschnitt 14: R2 = Release-Prüfung vom 2026-11-27 (Side-Load 3b49f2f7c), R3 = M-5 vom 2026-11-28 (Image mp.2). Gegen mp.1 hätte das Skript R2 und R3 verlangt (`MCodeHandler.cs`, ae85dd5b5), gegen mp.3 ebenfalls (`MCodeHandler.cs` und `JobProcessor.cs` aus Sync #275, nach M-5).

**R2 Release-Smoke für jedes Tag, auch für reine DSF-rcs.** Block 0, E, RG (Stufe 2) und JL, mit Side-Load des Kandidaten. Block 1 dauert etwa 10 min (`lab-test-plan.md:74`), JL ist noch nicht gemessen.

**R3 Erster Druck vor dem Tag, wenn der Jobpfad geändert ist.** Hat der Diff aus R1 `Files/JobProcessor.cs`, `Files/MacroFile.cs`, `Files/CodeFile.cs`, die Jobcodes in `Codes/Handlers/MCodeHandler.cs` oder `Link/Channel/` berührt, läuft M-5 (Job aus `mfm-recovery-job.py`, Stufe 4, Tim vor Ort, am 2026-11-28 7 min, `lab-test-plan.md:344`, `:1067`) vor dem Tag. M-5 bildet den Ablauf von ST1 mit zwei Recoveries nach (`lab-test-plan.md:344`).

### Ebene 4: Erkennen im Feld (Vorschlag, gehört nicht in dieses Repository)

ST1 blieb 6,5 h unbemerkt. Ein Wächter in chx350-config (`daemon.g`) oder im QA-Plugin meldet, wenn `state.status` "processing" ist und `job.filePosition` sich länger als eine Grenze nicht ändert. Die Grenze kommt aus den QA-Daten vergangener Jobs (`/opt/dsf/sd/QualityAssurance/qa.db`), nicht aus einer Schätzung.

## 5. Rückprobe an ST1 und ST2

| Maßnahme | ST1 | ST2 |
|---|---|---|
| U2 Szenario J2 | nur mit erzwungener Verschachtelung sicher | nein |
| U4 Referenzablauf | ja, sobald das Szenario den Fehler erreicht | ja, wie links |
| U5 Kontextmatrix | ja (`M24` × Makro mit `M99` × Update gehalten) | ja (`M24` × HTTP × Pause im Handler) |
| U6 Stolperdraht | ja, als Pflicht zur Einordnung des neuen `await` | nein, ST2 war alter Code, der Draht meldet nur Änderungen |
| U7 Fuzz | wahrscheinlich | wahrscheinlich |
| JL-2 | ja, auf der Maschine traf es 2 von 2 Recoveries (Journal 23:38:27 und 06:08:06) | nein |
| R1/R2 | ja, der Diff nach dem Lab-Lauf hätte JL ausgelöst | nur über die Unit-Tests |
| R3 M-5 | ja, derselbe Ablauf wie beim ersten Druck | nein |
| M-6 Abschnitt B | ja, Auto-Resume nach Fehlalarm durch echte Fehlförderung | nein |
| U10 Makro-Smoke | nein, ST1 braucht eine Verschachtelung, die U10 nicht erzwingt | nein |

## 6. Grenzen

- Fehler der Bewegung in `pause.g` und `resume.g` brauchen weiter Stufe 4.
- Timing, das nur auf der Hardware auftritt, findet U5 nur, wenn die Verschachtelung in der Matrix steht.
- Logikfehler in CHX-Makros (wie ST3) gehören in chx350-config.
- U10 ist nur so treu wie der Auswerter der Fake-Firmware. Was RRF anders auswertet, findet erst M-6, M-7 oder ein Lauf am Drucker.
- M-6 und M-7 brauchen Tim vor Ort und laufen deshalb nur zum Release oder bei Änderungen im Job- und Makropfad.

## 7. Phasen

Entschieden (Tim, 2026-11-30): Das Einfrieren des Ist-Zustands ist eine eigene Phase. Sie beginnt erst, wenn die Fake-Firmware nach RRF arbeitet und DSF gegen die CHX-Makros läuft. Was dabei an Fehlern auftaucht, wird vorher behoben.

Grundsatz für das Einfrieren: Kein bekannter Fehler wird eingefroren. Ein Szenario mit offenem Befund bekommt keine Referenzdatei, es bleibt `[Explicit]` mit Verweis auf den Befund, bis der Fix da ist. Das folgt Tims Regel "keine known-bad Baselines, beheben oder abschalten" (2026-11-01).

### Phase 0: Sofort, ohne Abhängigkeiten (klein)

- R1: Baum-Hash im Protokoll von `run-lab-tests.py`, Skript für den Diff seit dem letzten bestandenen Lauf, Ausnahme nur mit Eintrag in Abschnitt 14.
- R3: M-5 vor dem Tag, wenn der Diff den Jobpfad berührt. M-5 gibt es schon.
- U8: Tabelle "Upstream-Commit, Muster, Test" in jedem Sync-PR.
- K1: chx350-config als Submodul, Stand nach D7.

Ergebnis: Ein Nachzügler nach dem Lab-Lauf, wie #268, ist vor dem Tag sichtbar.

Stand 2026-11-30: umgesetzt (R1 mit `release-gate.py` und den Feldern in `lab-test-plan.md` Abschnitt 11, R2 und R3 als Zeile in Abschnitt 4 dort, U8 mit `upstream-sync-table.py`, K1 mit dem Inventartest als erstem Test auf dem Pin). Für das nächste Tag sind R2 und R3 offen, siehe R1.

### Phase 1: Fake-Firmware nach RRF (groß)

- U1: Pause-Zustände von RRF in der Fake-Firmware.
- U11 vorbereiten: Ereignisse über `M957` (RRF startet `filament-error.g` auf dem Kanal AutoPause mit D, B, P und S, `GCodes3.cpp:1605-1631`, `Event.cpp:108-129`) und das Jobende mit `stop.g` kommen mit U1. Danach fehlen noch `M703` (`GCodes2.cpp:4529-4548`), eine Uhr für `state.upTime`, Achs- und Extruderpositionen aus `G1`, `G10`, `G11` und `M92 E` und der Filamentmonitor im Objektmodell. Im Abzug des Lab-Druckers ist der Wochentest fällig und das geladene Filamentprofil steht nicht im Pin; U11 setzt beides im Test. Stand 2026-11-30: erledigt mit `FakeFirmware.EmulateMachine` nach RRF 00da63feb: Positionen aus `G0`/`G1` (mit `R`, `M82`/`M83`, `G90`/`G91`), Uhr für `state.upTime` aus Fahrzeiten, `G4` und `M400`, `G10`/`G11` mit `M207`, Werkzeugwechsel mit `T` und Restore Point 2, `M568`/`M116`, `M703`, Restore Point 1 bei Pause und Resume, `job.file.fileName` während des Drucks und der Filamentmonitor über `FakeFirmware.SetFilamentMonitorPercentages`. Protokolltests in `src/UnitTests/FakeFirmware/FakeFirmwareMachineTests.cs`. `M92 E` ist nicht nachgebaut, M-5 erreicht es nicht; die Liste der Lücken steht in `FakeFirmwareMachine.cs`.
- U3: Helfer für die Invarianten I1 bis I5.
- Auswerter der Fake-Firmware für die Konstrukte der CHX (Liste in U10), Objektmodell-Abzug des Lab-Druckers, Laden der Makros aus dem Pin (K2), automatische Antworten auf Meldeboxen. Stand 2026-11-30: automatische Antworten auf Meldeboxen erledigt (Branch `feature/fake-message-box-answers`). Die Fake-Firmware baut `M291` und `M292` nach RRF 00da63feb nach: Modi S0 bis S7 mit P, R, T, J, K, L, H, F und Achsknöpfen samt RRFs Prüfungen und Fehlertexten (`GCodes7.cpp:14-172`, `MessageBox.cpp:48-120`, `:203-270`), die Warteschlange mit acht Boxen (`Config/Configuration.h:91`), `state.messageBox` als Kopf der Warteschlange (`RepRap.cpp:361`, `MessageBox.cpp:17-30`), `input` je wartendem Kanal und `result` -1 nach Abbruch mit J2 (`GCodeBuffer.cpp:1405-1424`). Ein Abbruch ohne J2 beendet nur das Makro der Box, auf der untersten Ebene die Datei und mit `FakeFirmware.EmulatePrinting` den Druck (`GCodes.cpp:627-648`, `:3894-3918`). `FakeFirmwareHost.AnswerMessageBoxes(policy)` antwortet wie DWC: Er liest `state.messageBox` aus dem Modell von DSF und schickt `M292` asynchron auf dem Kanal HTTP, im Format von DWC (`MessageBoxDialog.vue:264-288`), also über denselben Weg wie ein Klick in DWC. Ohne Policy gilt `FakeMessageBoxAnswerer.AcceptDefaults`: OK, die Vorgabe aus F, sonst die erste Wahl oder die Grenze; nur S0 bleibt offen. Eine Antwort, die DWC nicht geben kann (Abbruch ohne Abbruchknopf, Wert außerhalb der Grenzen), stoppt den Antworter mit `Fault`. Nicht nachgebaut: der Zeitablauf von Boxen (`RepRap.cpp:808-811`, `MessageBox.cpp:181-190`), die Kürzung auf 1 s (`MessageBox.cpp:69-77`), das Echo auf USB, Telnet und Aux (Gcodes.md:3961) und Längengrenzen. Tests: `src/UnitTests/FakeFirmware/FakeFirmwareMessageBoxTests.cs` (Protokoll gegen die RRF-Zeilen) und `FakeMessageBoxAnswererTests.cs` (DSF mit Makro, blockierenden Boxen aller CHX-Modi und `input`). Wiki und RRF-Code gehen auseinander: Gcodes.md:3950-3952 nennt Vorgaben für L und H bei S5 bis S7, RRF setzt ohne L und H keine Grenzen (`MessageBox.cpp:203-270`). Gcodes.md:3990 sagt, P gelte nur bei S3 und werde bei R ignoriert; RRF bricht mit `M292 P1` jede blockierende Box ab und ignoriert dann R (`GCodes7.cpp:129-134`). Für nicht blockierende Boxen verlangt Gcodes.md:3990 die passende Sequenznummer, `S0` oder kein S schließt aber den Kopf jeder Art (`MessageBox.cpp:139`). Laut Gcodes.md:3962 beendet J1 den ganzen Dateistapel, RRF beendet nur das Makro der Box (`GCodes.cpp:632-645`); `input` nach J2 ist dort undefiniert, im Code `null` nach Abbruch (`GCodes7.cpp:130-134`, `GCodeBuffer.cpp:1414`) und die Vorgabe nach Zeitablauf (`MessageBox.cpp:186`). Kein DSF-Befund.
- Jede neue Fähigkeit der Fake-Firmware bekommt Protokolltests gegen den RRF-Code, wie `FakeFirmwareProtocolTests`. Optional der Differenztest des Auswerters gegen RRFs `ExpressionParser`: machbar als Harness in `Tools/` des RRF-Forks wie `variable-test` (dazu `ExpressionParser.cpp`, `ObjectModel.cpp`, `NumericConverter.cpp` mit Ersatz für `GCodeBuffer` und `RepRap`), Korpus aus den Testfällen und den Ausdrücken des Pins.

Abschluss: bestehende Suite grün, Lückenliste des Auswerters bekannt.

### Phase 2: DSF gegen die CHX-Makros laufen lassen, Befunde beheben (mittel bis groß, Umfang offen)

- U10: Makro-Smoke über alle Dateien des Pins. Stand 2026-11-30: umgesetzt, von 153 Dateien Passed 140, FakeGap 11, ChxWaits 2, DsfFailure 0 (vor dem MS2-Fix #291: Passed 138, DsfFailure 2; vor der Nachbildung aus J9: FakeGap 12 mit `M702`, ChxWaits 1). DSF-Befunde MS1 (niedrig, behoben in #298) und MS2 (hoch, behoben in #291), beide Upstream-Code; CHX-Befund CS1. Seit #298 legt der Runner `sys/generated` nicht mehr an; ohne den MS1-Fix wären 14 Dateien DsfFailure, der Smoke-Lauf sichert MS1 also mit ab.
- U2: Szenarien J1 bis J8, dazu M-6 als Unit-Szenario. Stand 2026-11-30: J1 bis J10 sind da (`src/UnitTests/Chx/JobPatterns/`). J1 bis J8: 40 grün, keines explizit. JP1 ist durch die Laborprüfung vom 2026-11-30 widerlegt und geschlossen.
  - J9 Filamentwechsel in der Pause (`J9FilamentChange.cs`): 1 grün, 2 explizit mit den neuen CHX-Befunden FC1 und FC2.
  - M-6 als Unit-Szenario (#309, `M6FilamentFeedScenario.cs`): 10 von 10 grün, keines explizit. Die Fake-Firmware bildet dafür den Filamentmonitor mit eigenem P=4, `job.layer` aus weitergeleiteten Schichtkommentaren, `daemon.g` auf dem Kanal Daemon, `M581.1`-Ausdruckstrigger und `M118` nach. `daemon.g` läuft als Auszug, die volle Datei bräuchte etwa 7 min je Lauf. CHX-Befund MC1 (zwei Kommentare in `daemon.g` mit "layer" gehen bei jedem Durchlauf an RRF). Abweichungen von der L5-Tabelle in D: Nur der Monitor meldet, einmal; der Pfad `filament-error.g:111-114` wird nicht erreicht.
  - J10 Türschleife von prepare.g (#299): 6 grün, keines explizit; CHX-Befund DC1.
  - U2 und U5 hatten M0, M1 und M2 beide in der Fake-Firmware nachgebaut. Es gibt jetzt eine Fassung: der erste Aufruf und die späte Antwort aus U2 (seit 1f9234626 gilt ein Binärcode wie in RRF schon im ersten Aufruf als ausführend), die Simulation aus U5, dazu `DoSync` nach RRF für File (`GCodes.cpp:6017-6021`). Die Kontextmatrix bleibt dabei unverändert.
- U5: Kontextmatrix. Stand 2026-11-30 spät: 384 Zellen, 307 grün, 61 begründet ausgelassen, 16 `[Explicit]` mit TK3. Behoben und wieder in der Matrix: CM1 (#294, 14 Zellen), CM2 (#295, 1), CM3 (#296, 9), TK4 (#297, 4). CM4 ist geschlossen (#295): Die Matrix-Logs zeigen das verkettete `M32` nur einmal, die Annahme war dieselbe wie bei JP1. Neu aus denselben Logs: CM5 (mittel, Upstream-Code, aus Code und Fake-Firmware): Das Ende eines Jobs, der mit `M32` auf eine andere Datei verkettet, beendet in RRF auch den verketteten Druck, weil beide auf der Basisebene dieselbe Datei-ID haben. Behoben in #306 (gemergt 2026-12-01). Umbau in `fix/chained-m32-one-print`: Ein Durchlauf der Job-Schleife ist ein Druck über die Datei und die per `M32` verketteten Dateien, wie RRF die gedruckte Datei ersetzt. Das schließt zwei Lücken von #306: Ein Client-`M32` zwischen den Dateien schloss die verkettete Datei, während RRF weiterdruckte, und ein Abbruch durch DSF zwischen den Dateien ließ RRF weiterdrucken.
- U7: Fuzz (#308, `src/UnitTests/Fuzz/JobLifecycleFuzz.cs`). In CI 60 Eingaben je PR (etwa 35 s) und 240 im Wochenlauf; Seeds 1 bis 10 mit je 240 Eingaben grün. Befunde FZ1 bis FZ7, je ein Repro `[Explicit]` in `JobLifecycleFindings.cs`, der Fuzz meidet sie. Behoben: FZ1 (a) (#310, M0 aus einem anderen Kanal prüft bei pausiertem Job den Status von RRF). Offen: FZ1 (b) (braucht eine Meldung des Fortsetzens von RRF, Thema für Chris), FZ2 (nach #306, beide im Jobende von `JobProcessor`), FZ3 (zur Entscheidung durch Tim: der Fehlereintrag ist die Spur von ST1, I4 hängt daran), FZ4 und FZ7 (RRF; FZ4 ganz Upstream, FZ7 im Kern Upstream, Weg hinein teils Fork-Code), FZ5, FZ6.
  - Erweitert am 2026-12-01 (`test/fuzz-m32-chain-pause-abort`), nachdem CM5 und PA1 behoben sind: Jobdateien verketten mit `M32` auf eine zweite Datei, `pause.g` endet mit `M99` oder `abort`. I3 zählt bei einem verketteten Druck die zweite Datei ab der Übergabe (`JobInvariants.CheckEndChainedAsync`); vorher konnten ausgeführte Codes der ersten Datei an denselben Bytepositionen fehlende Codes der zweiten verdecken, auch in `ChainedM32End` und `ChainedM32Pause`. Seeds 1 bis 20 mit je 60 Eingaben grün.
  - Neue Befunde: FZ8 (niedrig, Upstream-Code: beendet `abort` das `pause.g`, schließt DSF das `M25` mit leerer Antwort ab, RRF antwortet später), FZ9 (mittel, Upstream-Code: ein `M32` der Jobdatei, das RRF mit einer Pause verwirft, läuft nie in RRF, DSF druckt trotzdem die verkettete Datei; Ursache wie FZ6), FZ10 (mittel, RRF-Code: eine Pause direkt nach einem verkettenden `M32` meldet die Position des `M32` in der alten Datei, DSF spult die verkettete Datei dorthin). Repros für FZ8 und FZ9 deterministisch, für FZ10 nur über `ReplayJobLifecycle`.
  - Behoben am 2026-12-01 (#319): FZ6 und FZ9, eine Ursache. DSF folgt einem `M0`/`M1`/`M2` und einem `M23`/`M32` der Jobdatei erst, wenn RRF den Code ausgeführt hat (`MCodeHandler.CodeExecutedAsync`), denn RRF beendet den Druck oder ersetzt die Datei erst dann (bei `M23` beendet DSF den Job ebenso). Der Job liest nicht über einen solchen Code hinaus, bevor er fertig ist; verwirft eine Pause den Code, sendet DSF ihn nach dem Fortsetzen erneut. Das gilt nur für Codes der Jobdatei selbst; ein solcher Code in einem Makro des Jobs bleibt im Handler wie vorher, weil der Job schon über den Makroaufruf hinaus gelesen hat. Beide Repros laufen in CI, der Fuzz lässt Stopp-Code und `M32` auch nach einem Makro zu. Seeds 1 bis 20 mit je 60 Eingaben grün (913 s), darunter 19 Eingaben mit dem Stopp-Code direkt nach einem Makro, 84 mit dem `M32` direkt nach einem Makro und 28 direkt nach einem `M226`.
  - FZ10 hat Upstream in RRF 98f07e791 behoben (`StartPrinting` setzt die Position des Binärparsers). Der Fix kommt mit RRF #127 und dem Pin #318. Die Fake-Firmware folgt 98f07e791 in #320: Position am Druckstart und nach einer asynchronen Pause (`RestartFrom`), `M25` in der Jobdatei mit Grund gcode; nicht nachgebildet sind `ForkFrom` (kein `M606`) und die Achsen je Bewegungssystem (die Fake-Firmware hat eines). Der Fuzz hat keine Sperre um das `M32` mehr; Seeds 1 bis 20 mit je 60 Eingaben grün (913 s), die FZ10-Eingabe von Seed 10 läuft 20 von 20 Mal durch. Der Repro von FZ10 ist jetzt deterministisch.
- U6: Inventur der Token-Stellen ist gemacht (TK1 bis TK4). TK1, TK2 und TK4 (#297: `M37 P` aus einer Jobdatei geht an RRF, das ihn ablehnt) sind behoben. Offen ist TK3 (seit U5 zufällig reproduziert, Zellen mit `M99` nach `M260`/`M261` explizit); der zentrale Token-Fix wartet auf Tims Gespräch mit Chris.
- Weitere Befunde aus Phase 1 und 2: EV1 (`exists()` eines SBC-Felds mit null, behoben in #301), EV2 (ganzzahlige SBC-Floats kommen als int bei RRF an, PR #302), PA1 (RRF: ein abgebrochenes pause.g meldet die Pause nicht an DSF, wenn das `M25` in einem Makro lief; Tests in #300, 12 davon explizit bis zum RRF-Fix, siehe D11). CHX-Befunde für chx350-config: CS1, FC1, FC2, DC1.
- Aus dem Unit-Lauf: UT1 (hängender Kanal, wenn ein Meta-Befehl oder G0-G3 eines Makros fehlschlägt, während die Makrodatei gesperrt ist; Fork-Code trifft Upstream-Code, steckt im veröffentlichten mp.3) behoben in #307, UT2 (Test-Timing) dort ebenfalls. UT4 (`abort` gab die Sperre seines Kanals frei, bevor alle Dateien abgebrochen waren, das aufrufende Makro lief weiter; Upstream-Code) behoben in #312; der Fix allein beendet auch das Hängen von UT1.
- Differenztest des Auswerters (aus Phase 1 und 5 vorgezogen): #311 mit dem RRF-Werkzeug `Tools/expression-diff` (Meltingplot/RepRapFirmware#126). 3261 Zeilen aus Testfällen und dem CHX-Pin stimmen nach den Fixes der Fake-Firmware mit RRFs `ExpressionParser` überein. Befunde ED1 (Fake gibt Float-Ergebnisse ohne Stellenzahl an DSF) und ED2 (RRF-Host-Werkzeuge ohne `-fsingle-precision-constant`). DSFs eigener Auswerter ist noch nicht gegen den Korpus geprüft.
- Orakel sind nur die Invarianten I1 bis I5, noch keine Referenzdateien.

Befundschleife für jede Abweichung:
- DSF-Fehler: Fix nach CLAUDE.md "Bug fixes" in einem eigenen PR mit fork-eigenem Unit-Test. Vorher prüfen, ob Upstream ihn schon behoben hat, dann dessen Fix übernehmen. Kandidat für die Upstream-Meldung.
- Fehler der Fake-Firmware: in der Fake-Firmware beheben, gegen den RRF-Code belegt.
- Fehler der CHX-Makros: an chx350-config, wie ST3.
- Gewolltes Verhalten: im Szenario begründen.

Befunde stehen in `design/open-findings.md`, bis sie behoben sind.

Abschluss: Alle Makros und Szenarien laufen. Im Job- und Makropfad ist kein Befund offen, außer Tim hat ihn ausdrücklich zurückgestellt.

### Phase 3: Abgleich an der Maschine (mittel, mit Tim)

- Jobende ohne `stop.g` belegen, JL in Kategorie `Approval`, L2 Gegenprobe auf mp.1, L3 Vergleich der Abläufe von Fake-Firmware und Maschine, K5 Abgleich der Dateien im Runner.
- Generator `mfm-esteps-job.py`, erste Läufe von M-6 und M-7 mit Tim vor Ort. Die Erwartung der Variante "Filament schwankt" wird hier festgelegt.
- Befunde laufen durch dieselbe Schleife wie in Phase 2. Eine Abweichung zwischen Fake-Firmware und Maschine ist ein Befund gegen die Fake-Firmware.

Abschluss: Fake-Firmware und Maschine stimmen in den JL-Szenarien überein, M-6 und M-7 haben einmal bestanden.

### Phase 4: Ist-Zustand einfrieren (mittel)

Voraussetzung: Phase 2 und 3 abgeschlossen.

- U4: Referenzdateien aus dem behobenen Stand erzeugen und einchecken.
- U6: Token-Liste verbindlich, jede Änderung lässt den Test fehlschlagen.
- U9: Gegenproben der Szenarien dokumentiert.
- K3 und K4: Pin-Updates als PR, Workflow in chx350-config.
- Release-Umfang: R2 mit JL, M-6 und M-7 nach D8, `lab-test-plan.md` Abschnitt 4 angepasst.

Abschluss: Jede Änderung des Verhaltens im Job- und Makropfad lässt CI fehlschlagen, bis sie im PR begründet ist.

### Phase 5: Ausbau (laufend)

- U7 im wöchentlichen Lauf mit neuem Seed.
- Variante "Filament schwankt" von M-6 im Release-Umfang, wenn ihre Erwartung stabil ist.
- Feldwächter (Ebene 4), JL im Standardlauf (D1), Differenztest des Auswerters, falls nicht schon in Phase 1.

## 8. Entscheidungen für Tim

- D1: JL ist ein echter Druckjob ohne Bewegung und Heizen bei nicht referenzierten Achsen. Zuerst in `Approval` (wie die Jobdateien seit 2026-11-25), später im Standardlauf?
- D2: Release-Smoke (R2) Pflicht für jedes Tag, Ausnahme nur mit Eintrag in Abschnitt 14 (R1)? **Entschieden (Tim, 2026-11-30): ja, Pflicht.**
- D3: M-5 vor dem Tag, wenn der Jobpfad geändert ist (R3)? **Entschieden (Tim, 2026-11-30): "die prüfung muss auch virtuell laufen als virtuelle sequenze mit der fake firmware".** Umgesetzt als R3 (M-5 an der Maschine) und U11 (dieselbe Sequenz gegen die Fake-Firmware in CI).
- D4: Referenzabläufe (U4): Jede gewollte Verhaltensänderung kostet eine begründete Aktualisierung im PR. Einverstanden?
- D5: Feldwächter (Ebene 4) in `daemon.g` oder im QA-Plugin?
- D6: Gegenprobe L2 mit DSF mp.1 als Side-Load?
- D7: chx350-config als Submodul in DSF (K1), und welcher Stand: der des Images oder der Branch `3.7`? Workflow in chx350-config, der die CHX-Tests von DSF laufen lässt (K4)? **Entschieden (Tim, 2026-11-30): Stand des Images.** K4 ist noch offen.
- D8: M-6 ändert im Job `M92 E` und vorübergehend `global.mfm_feed_min_ratio`. Einverstanden, und gehört M-6 zum Release-Umfang oder nur zu Änderungen im Jobpfad?
- D9: M-7 überschreibt die NLE-Datei des geladenen Filaments: sichern und zurückspielen oder das neue Ergebnis übernehmen?
- D10: Fake-Firmware weiterbauen oder ein echtes RRF unter Linux (Docker) gegen DSF laufen lassen? **Entschieden (Tim, 2026-11-30): Fake-Firmware behalten.** Andys Zweige liefern kein laufendes RRF: `3.7-docker` ist ein Devcontainer für den Cross-Build auf echte Boards, `3.7-unit-tests` (1dc86e1df) testet reine Mathematik mit g++ und schaltet Objektmodell und SBC-Schnittstelle ab (`HAS_SBC_INTERFACE 0`). RRF und unser FreeRTOS haben kein Linux-Ziel, ein eigener Port bräuchte Ersatz für CoreN2G, Step-Timer, DMA, CAN und den SPI-Link. Gegen das Auseinanderlaufen von Fake-Firmware und RRF stehen L3 (Abgleich an der Maschine) und R3 (M-5 an der Maschine).
- D11: PA1 liegt in RRF (Upstream-Code 711d21892). Im Fork beheben oder auf Chris warten? **Entschieden (Tim, 2026-11-30): im Fork beheben**, mit der passenden Änderung der Fake-Firmware; Meldung an Chris danach.
