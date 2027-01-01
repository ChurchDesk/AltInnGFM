-- Knytter DGM-meldingen til bestillingen den opprettet. Kan kjøres flere ganger.
-- Kjøres på G6_Logg etter dgm-egne-tabeller.sql.
USE [G6_Logg]
GO
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

IF COL_LENGTH('dbo.DGM_KO', 'BestillingGuid') IS NULL
    ALTER TABLE dbo.DGM_KO ADD BestillingGuid uniqueidentifier NULL;           -- hos fellesrådet
IF COL_LENGTH('dbo.DGM_KO', 'KrematoriumBestillingGuid') IS NULL
    ALTER TABLE dbo.DGM_KO ADD KrematoriumBestillingGuid uniqueidentifier NULL; -- hos krematoriet
GO
IF INDEXPROPERTY(OBJECT_ID('dbo.DGM_KO'), 'IX_DGM_KO_BestillingGuid', 'IndexID') IS NULL
    CREATE INDEX IX_DGM_KO_BestillingGuid ON dbo.DGM_KO (BestillingGuid);
IF INDEXPROPERTY(OBJECT_ID('dbo.DGM_KO'), 'IX_DGM_KO_KrematoriumBestillingGuid', 'IndexID') IS NULL
    CREATE INDEX IX_DGM_KO_KrematoriumBestillingGuid ON dbo.DGM_KO (KrematoriumBestillingGuid);
GO

CREATE OR ALTER PROCEDURE dbo.DgmSettBestilling
    @LoggGuid uniqueidentifier,
    @BestillingGuid uniqueidentifier,
    @Krematorium bit
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    UPDATE dbo.DGM_KO
       SET BestillingGuid = CASE WHEN @Krematorium = 0 THEN @BestillingGuid ELSE BestillingGuid END,
           KrematoriumBestillingGuid = CASE WHEN @Krematorium = 1 THEN @BestillingGuid ELSE KrematoriumBestillingGuid END
     WHERE LoggGuid = @LoggGuid;

    SELECT CONVERT(bit, CASE WHEN @@ROWCOUNT = 1 THEN 1 ELSE 0 END) AS lagret;
END;
GO

CREATE OR ALTER PROCEDURE dbo.DgmOppfolging
AS
BEGIN
    SET NOCOUNT ON;

    SELECT Id, HendelseId, BestillingGuid, KrematoriumBestillingGuid, MottattUtc, JobbStatus, Status,
           Forsok, ReservertTilUtc, FeilSteg, Feilmelding, FeiletUtc, LoggGuid
    FROM dbo.DGM_KO
    WHERE JobbStatus = 3
       OR (JobbStatus = 1 AND ReservertTilUtc <= SYSUTCDATETIME())
    ORDER BY Id;
END;
GO

-- Fyll ut meldinger som alt er registrert i DGM_LOGG. Type 201 er svaret fra bestillingen.
-- Forrige type 200 (fellesråd) eller 300 (krematorium) viser hvem svaret gjelder.
WITH Svar AS (
    SELECT s.HendelseId, TRY_CONVERT(uniqueidentifier, LEFT(s.Beskrivelse, 36)) AS Guid, f.TypeLogg,
           ROW_NUMBER() OVER (PARTITION BY s.HendelseId, f.TypeLogg ORDER BY s.Id DESC) AS Nr
    FROM dbo.DGM_LOGG s
    CROSS APPLY (SELECT TOP (1) l.TypeLogg FROM dbo.DGM_LOGG l
                 WHERE l.HendelseId = s.HendelseId AND l.Id < s.Id AND l.TypeLogg IN (200, 300)
                 ORDER BY l.Id DESC) f
    WHERE s.TypeLogg = 201 AND LEN(s.Beskrivelse) = 36
      AND TRY_CONVERT(uniqueidentifier, LEFT(s.Beskrivelse, 36)) IS NOT NULL
)
UPDATE k
   SET BestillingGuid = ISNULL(k.BestillingGuid, f.Guid),
       KrematoriumBestillingGuid = ISNULL(k.KrematoriumBestillingGuid, c.Guid)
FROM dbo.DGM_KO k
LEFT JOIN Svar f ON f.HendelseId = k.HendelseId AND f.TypeLogg = 200 AND f.Nr = 1
LEFT JOIN Svar c ON c.HendelseId = k.HendelseId AND c.TypeLogg = 300 AND c.Nr = 1
WHERE (k.BestillingGuid IS NULL AND f.Guid IS NOT NULL)
   OR (k.KrematoriumBestillingGuid IS NULL AND c.Guid IS NOT NULL);
GO
