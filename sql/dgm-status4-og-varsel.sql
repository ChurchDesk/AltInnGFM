-- 1) JobbStatus = 4: ingen av mottakerne i meldingen er våre kunder.
-- 2) E-postvarsel om jobber som har feilet eller blitt stående.
-- Kan kjøres flere ganger.
-- Kjøres på G6_Logg etter dgm-egne-tabeller.sql og dgm-bestillingguid.sql.
USE [G6_Logg]
GO
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

-- 0 venter, 1 pågår, 2 fullført, 3 feilet, 4 ikke vår kunde
CREATE OR ALTER PROCEDURE dbo.DgmAvsluttJobb
    @Id int,
    @Reservasjon uniqueidentifier,
    @Fullfort bit,
    @IkkeKunde bit = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    UPDATE dbo.DGM_KO
       SET JobbStatus = CASE WHEN @Fullfort = 0 THEN 3 WHEN @IkkeKunde = 1 THEN 4 ELSE 2 END,
           Reservasjon = NULL,
           ReservertTilUtc = NULL
     WHERE Id = @Id AND JobbStatus = 1 AND Reservasjon = @Reservasjon;

    SELECT CONVERT(bit, CASE WHEN @@ROWCOUNT = 1 THEN 1 ELSE 0 END) AS oppdatert;
END;
GO

-- Rett opp meldinger som alt er avsluttet uten at noen behandling startet.
UPDATE k
   SET JobbStatus = 4
FROM dbo.DGM_KO k
WHERE k.JobbStatus = 2
  AND k.Status IS NULL
  AND k.BestillingGuid IS NULL
  AND k.KrematoriumBestillingGuid IS NULL
  AND NOT EXISTS (SELECT 1 FROM dbo.DGM_LOGG l WHERE l.HendelseId = k.HendelseId);
GO

SELECT JobbStatus, COUNT(*) AS Antall FROM dbo.DGM_KO GROUP BY JobbStatus ORDER BY JobbStatus;
GO

---------------------------------------------------------------- E-postvarsel

-- Jobber som alt har feilet, merkes som varslet, så du ikke får e-post om gamle feil.
IF COL_LENGTH('dbo.DGM_KO', 'VarsletUtc') IS NULL
BEGIN
    ALTER TABLE dbo.DGM_KO ADD VarsletUtc datetime2 NULL;
    EXEC (N'UPDATE dbo.DGM_KO SET VarsletUtc = SYSUTCDATETIME()
            WHERE JobbStatus = 3 OR (JobbStatus = 1 AND ReservertTilUtc <= SYSUTCDATETIME())');
END;
GO

-- Som før, men nullstiller varselet slik at et nytt forsøk som feiler, varsles på nytt.
CREATE OR ALTER PROCEDURE dbo.DgmReserverNeste
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

    DECLARE @Jobb TABLE (
        id int NOT NULL,
        loggGuid nvarchar(36) NOT NULL,
        linkGuid nvarchar(40) NOT NULL,
        beskrivelse nvarchar(max) NOT NULL,
        reservasjon uniqueidentifier NOT NULL
    );

    ;WITH Neste AS (
        SELECT TOP (1) *
        FROM dbo.DGM_KO WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
        WHERE JobbStatus = 0
        ORDER BY Id
    )
    UPDATE Neste
       SET JobbStatus = 1,
           Reservasjon = NEWID(),
           ReservertTilUtc = DATEADD(minute, 15, SYSUTCDATETIME()),
           Forsok = Forsok + 1,
           FeilSteg = NULL,
           Feilmelding = NULL,
           FeiletUtc = NULL,
           VarsletUtc = NULL
    OUTPUT inserted.Id, CONVERT(nvarchar(36), inserted.LoggGuid), inserted.HendelseId,
           inserted.Beskrivelse, inserted.Reservasjon
    INTO @Jobb;

    SELECT id, loggGuid, linkGuid, beskrivelse, reservasjon FROM @Jobb;
END;
GO

CREATE OR ALTER PROCEDURE dbo.DgmHentVarsler
AS
BEGIN
    SET NOCOUNT ON;

    SELECT TOP (50) Id, HendelseId, JobbStatus, Forsok, MottattUtc, FeilSteg, Feilmelding
    FROM dbo.DGM_KO
    WHERE VarsletUtc IS NULL
      AND (JobbStatus = 3 OR (JobbStatus = 1 AND ReservertTilUtc <= SYSUTCDATETIME()))
    ORDER BY Id;
END;
GO

CREATE OR ALTER PROCEDURE dbo.DgmSettVarslet
    @Id int,
    @Forsok int
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE dbo.DGM_KO
       SET VarsletUtc = SYSUTCDATETIME()
     WHERE Id = @Id AND Forsok = @Forsok AND VarsletUtc IS NULL;
END;
GO
