# Kø for synk til Medarbeideren

Lagringen av en bestilling legger en jobb i `MEDARBEIDER_KO` (G6_Logg). AltInnGFM ber KipWebServices om å kjøre neste jobb.
KipWebServices leser bestillingen slik den er da, og synker den.

| Del | Hva |
|---|---|
| AltInnGFM | `sql/medarbeider-ko.sql`, `Services/MedarbeiderKo.cs`, `MedarbeiderKo:Enabled` i appsettings |
| KipWeb5API | `HentMedarbeiderVarsler` og `SettMedarbeiderVarslet` i `FunksjonerController` |
| KipWebServices | `StartMedarbeiderSynk`, `exeMedarbeiderNesteJobbWS`, `SynkMedarbeiderSeremoni`, `MedarbeiderBrukKo` i Web.config |

## Utrulling

1. Kjør `medarbeider-ko.sql` på G6_Logg.
2. Legg ut KipWebServices med `MedarbeiderBrukKo` = 0. Synken går fortsatt under lagringen.
3. Legg ut KipWeb5API og så AltInnGFM.
4. Kontroller at tjenestens bruker (g6admin) ser en bestilling med seremoni i G6:
   `SELECT KalenderGuid, Medarbeider_GUID FROM vKIPKalenderAvtaleWS WHERE KalenderGuid = '...'`
5. Test med én bestilling, uten å slå på køen for alle:
   `EXEC dbo.MedarbeiderLeggIKo @Fellesraad = '...', @BestillingGuid = '...'`
   Er bestillingen ikke synket fra før, opprettes avtalen i Medarbeideren. Raden i `MEDARBEIDER_KO` skal få status 2.
6. Sett `MedarbeiderBrukKo` = 1.

Tilbake til synk under lagring: sett `MedarbeiderBrukKo` = 0. Jobber som alt ligger i køen, blir fortsatt kjørt.

## Status

0 venter, 1 pågår, 2 fullført, 3 feilet, 4 ikke noe å synke, 5 erstattet av nyere jobb.

## Når en jobb feiler

- Trygge feil prøves tre ganger, med 2 og 4 minutters pause.
- Uteblir svaret når en avtale opprettes, prøves det ikke på nytt, fordi avtalen kan være opprettet likevel.
- Mottakeren i `DgmNotifications:Recipient` får e-post. `EXEC dbo.MedarbeiderOppfolging` viser årsaken.
- Kjør på nytt med `EXEC dbo.MedarbeiderProvIgjen @Id = ...`, eller lagre et nytt seremonitidspunkt på bestillingen.
