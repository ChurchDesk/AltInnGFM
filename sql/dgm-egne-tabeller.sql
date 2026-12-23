-- Flytter DGM-køen og DGM-loggen fra LOGG_KO til egne tabeller.
-- Erstatter dgm-feillogging.sql. Kan kjøres flere ganger, men kjør da også de to neste på nytt:
-- dgm-bestillingguid.sql og dgm-status4-og-varsel.sql.
--
-- Stopp AltInnGFM (både i produksjon og lokalt) mens skriptet kjører.
-- LOGG_KO endres ikke og ingen rader slettes der.
USE [G6_Logg]
GO
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

---------------------------------------------------------------- Tabeller

-- Én rad per mottatt melding.
IF OBJECT_ID('dbo.DGM_KO', 'U') IS NULL
CREATE TABLE dbo.DGM_KO (
    Id              int IDENTITY(1,1) NOT NULL CONSTRAINT PK_DGM_KO PRIMARY KEY,
    LoggGuid        uniqueidentifier NOT NULL CONSTRAINT DF_DGM_KO_LoggGuid DEFAULT NEWID()
                                              CONSTRAINT UQ_DGM_KO_LoggGuid UNIQUE,
    HendelseId      nvarchar(40)     NOT NULL CONSTRAINT UQ_DGM_KO_HendelseId UNIQUE,
    Beskrivelse     nvarchar(max)    NOT NULL,
    MottattUtc      datetime2        NOT NULL CONSTRAINT DF_DGM_KO_MottattUtc DEFAULT SYSUTCDATETIME(),
    JobbStatus      int              NOT NULL CONSTRAINT DF_DGM_KO_JobbStatus DEFAULT 0, -- 0 venter, 1 pågår, 2 fullført, 3 feilet, 4 ikke vår kunde
    Status          int              NULL, -- 1 startet, 2 begjæring hentet, 9 registrert, 10 krematorium, 98 ikke funnet, 99 feil
    Forsok          int              NOT NULL CONSTRAINT DF_DGM_KO_Forsok DEFAULT 0,
    Reservasjon     uniqueidentifier NULL,
    ReservertTilUtc datetime2        NULL,
    FeilSteg        nvarchar(100)    NULL,
    Feilmelding     nvarchar(max)    NULL,
    FeiletUtc       datetime2        NULL
);
GO
IF INDEXPROPERTY(OBJECT_ID('dbo.DGM_KO'), 'IX_DGM_KO_JobbStatus', 'IndexID') IS NULL
    CREATE INDEX IX_DGM_KO_JobbStatus ON dbo.DGM_KO (JobbStatus, Id);
GO

-- Alle stegene for hver melding.
IF OBJECT_ID('dbo.DGM_LOGG', 'U') IS NULL
CREATE TABLE dbo.DGM_LOGG (
    Id           bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_DGM_LOGG PRIMARY KEY,
    LoggGuid     uniqueidentifier NOT NULL,
    HendelseId   nvarchar(40)     NULL,
    TidspunktUtc datetime2        NOT NULL CONSTRAINT DF_DGM_LOGG_TidspunktUtc DEFAULT SYSUTCDATETIME(),
    TypeLogg     int              NOT NULL,
    Program      nvarchar(100)    NULL,
    Av           nvarchar(100)    NULL,
    Beskrivelse  nvarchar(max)    NULL
);
GO
IF INDEXPROPERTY(OBJECT_ID('dbo.DGM_LOGG'), 'IX_DGM_LOGG_HendelseId', 'IndexID') IS NULL
    CREATE INDEX IX_DGM_LOGG_HendelseId ON dbo.DGM_LOGG (HendelseId, Id);
GO
IF INDEXPROPERTY(OBJECT_ID('dbo.DGM_LOGG'), 'IX_DGM_LOGG_TypeLogg', 'IndexID') IS NULL
    CREATE INDEX IX_DGM_LOGG_TypeLogg ON dbo.DGM_LOGG (TypeLogg, Id);
GO

---------------------------------------------------------------- Prosedyrer
-- Navn, parametere og resultat er som før, så dagens API virker også mot de nye tabellene.

CREATE OR ALTER PROCEDURE dbo.DgmLagreMottak
    @LinkGuid nvarchar(40),
    @Beskrivelse nvarchar(max)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF NULLIF(LTRIM(RTRIM(@LinkGuid)), N'') IS NULL
       OR ISNULL(ISJSON(@Beskrivelse), 0) <> 1
        THROW 50001, 'Hendelses-ID eller JSON mangler eller er ugyldig.', 1;

    DECLARE @LoggGuid uniqueidentifier;

    BEGIN TRAN;

    -- Serialiser samtidige mottak med samme hendelses-ID.
    SELECT @LoggGuid = LoggGuid
    FROM dbo.DGM_KO WITH (UPDLOCK, HOLDLOCK)
    WHERE HendelseId = @LinkGuid;

    IF @LoggGuid IS NULL
    BEGIN
        SET @LoggGuid = NEWID();

        INSERT dbo.DGM_KO (LoggGuid, HendelseId, Beskrivelse)
        VALUES (@LoggGuid, @LinkGuid, @Beskrivelse);
    END;

    COMMIT;
    SELECT CONVERT(nvarchar(36), @LoggGuid) AS loggGuid;
END;
GO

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
           FeiletUtc = NULL
    OUTPUT inserted.Id, CONVERT(nvarchar(36), inserted.LoggGuid), inserted.HendelseId,
           inserted.Beskrivelse, inserted.Reservasjon
    INTO @Jobb;

    SELECT id, loggGuid, linkGuid, beskrivelse, reservasjon FROM @Jobb;
END;
GO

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

CREATE OR ALTER PROCEDURE dbo.DgmLagreFeil
    @Id int,
    @Reservasjon uniqueidentifier,
    @Steg nvarchar(100),
    @Feilmelding nvarchar(max)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    UPDATE dbo.DGM_KO
       SET FeilSteg = @Steg,
           Feilmelding = @Feilmelding,
           FeiletUtc = SYSUTCDATETIME()
     WHERE Id = @Id AND JobbStatus = 1 AND Reservasjon = @Reservasjon;

    SELECT CONVERT(bit, CASE WHEN @@ROWCOUNT = 1 THEN 1 ELSE 0 END) AS lagret;
END;
GO

CREATE OR ALTER PROCEDURE dbo.DgmOppfolging
AS
BEGIN
    SET NOCOUNT ON;

    SELECT Id, HendelseId, MottattUtc, JobbStatus, Status, Forsok, ReservertTilUtc,
           FeilSteg, Feilmelding, FeiletUtc, LoggGuid
    FROM dbo.DGM_KO
    WHERE JobbStatus = 3
       OR (JobbStatus = 1 AND ReservertTilUtc <= SYSUTCDATETIME())
    ORDER BY Id;
END;
GO

---------------------------------------------------------------- Flytt eksisterende jobber
-- Alle kørader kopieres med samme Id og status. Da stoppes fortsatt meldinger som sendes på nytt.
-- Leser gjennom LOGG_KO én gang og kan ta noen minutter. NOLOCK hindrer at andre må vente.
SET XACT_ABORT ON;
DECLARE @Feil nvarchar(200) = CASE WHEN COL_LENGTH('dbo.LOGG_KO', 'DgmFeilSteg') IS NULL
                                     OR COL_LENGTH('dbo.LOGG_KO', 'DgmFeilmelding') IS NULL
                                     OR COL_LENGTH('dbo.LOGG_KO', 'DgmFeiletUtc') IS NULL
    THEN N'NULL, NULL, CAST(NULL AS datetime2)' ELSE N'DgmFeilSteg, DgmFeilmelding, DgmFeiletUtc' END;

DECLARE @Sql nvarchar(max) = N'
SET IDENTITY_INSERT dbo.DGM_KO ON;

WITH Rader (Id, LoggGuid, LinkGuid, Beskrivelse, Tidspunkt, JobbStatus, Status, Forsok,
            Reservasjon, ReservertTilUtc, FeilSteg, Feilmelding, FeiletUtc, Nr) AS (
    SELECT Id, TRY_CONVERT(uniqueidentifier, Logg_guid) AS LoggGuid, LinkGuid, Beskrivelse, Tidspunkt,
           DgmJobbStatus, Status, DgmForsok, DgmReservasjon, DgmReservertTilUtc, ' + @Feil + N',
           ROW_NUMBER() OVER (PARTITION BY LinkGuid ORDER BY Id DESC)
    FROM dbo.LOGG_KO WITH (NOLOCK)
    WHERE DgmJobbStatus IS NOT NULL AND LinkGuid IS NOT NULL AND Beskrivelse IS NOT NULL
)
INSERT dbo.DGM_KO (Id, LoggGuid, HendelseId, Beskrivelse, MottattUtc, JobbStatus, Status, Forsok,
                   Reservasjon, ReservertTilUtc, FeilSteg, Feilmelding, FeiletUtc)
SELECT r.Id, ISNULL(r.LoggGuid, NEWID()), r.LinkGuid, r.Beskrivelse,
       CONVERT(datetime2, r.Tidspunkt AT TIME ZONE ''Central European Standard Time'' AT TIME ZONE ''UTC''),
       r.JobbStatus, r.Status, ISNULL(r.Forsok, 0), r.Reservasjon, r.ReservertTilUtc,
       r.FeilSteg, r.Feilmelding, r.FeiletUtc
FROM Rader r
WHERE r.Nr = 1
  AND NOT EXISTS (SELECT 1 FROM dbo.DGM_KO k WHERE k.HendelseId = r.LinkGuid);

SET IDENTITY_INSERT dbo.DGM_KO OFF;';
EXEC sys.sp_executesql @Sql;
GO

-- Kontroll
SELECT JobbStatus, COUNT(*) AS Antall FROM dbo.DGM_KO GROUP BY JobbStatus ORDER BY JobbStatus;
EXEC dbo.DgmOppfolging;
GO
