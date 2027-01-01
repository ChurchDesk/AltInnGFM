-- Kø for synk av seremonier til Medarbeideren (Labora). Samme mønster som DGM_KO.
-- Kjøres på G6_Logg. Kan kjøres flere ganger.
USE [G6_Logg]
GO
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

IF OBJECT_ID('dbo.MEDARBEIDER_KO', 'U') IS NULL
CREATE TABLE dbo.MEDARBEIDER_KO (
    Id              int IDENTITY(1,1) NOT NULL CONSTRAINT PK_MEDARBEIDER_KO PRIMARY KEY,
    Fellesraad      nvarchar(20)     NOT NULL,
    BestillingGuid  nvarchar(40)     NOT NULL,
    TidligereRessurser nvarchar(max) NULL, -- ressurser i G6 før endringen (id;id). Brukes til å fjerne dem i Medarbeideren.
    OpprettetAv     nvarchar(100)    NULL,
    OpprettetUtc    datetime2        NOT NULL CONSTRAINT DF_MEDARBEIDER_KO_OpprettetUtc DEFAULT SYSUTCDATETIME(),
    JobbStatus      int              NOT NULL CONSTRAINT DF_MEDARBEIDER_KO_JobbStatus DEFAULT 0, -- 0 venter, 1 pågår, 2 fullført, 3 feilet, 4 ikke noe å synke, 5 erstattet av nyere jobb
    Forsok          int              NOT NULL CONSTRAINT DF_MEDARBEIDER_KO_Forsok DEFAULT 0,
    NesteForsokUtc  datetime2        NULL,
    Reservasjon     uniqueidentifier NULL,
    ReservertTilUtc datetime2        NULL,
    AvsluttetUtc    datetime2        NULL,
    Feilmelding     nvarchar(max)    NULL,
    VarsletUtc      datetime2        NULL
);
GO
IF INDEXPROPERTY(OBJECT_ID('dbo.MEDARBEIDER_KO'), 'IX_MEDARBEIDER_KO_JobbStatus', 'IndexID') IS NULL
    CREATE INDEX IX_MEDARBEIDER_KO_JobbStatus ON dbo.MEDARBEIDER_KO (JobbStatus, Id);
IF INDEXPROPERTY(OBJECT_ID('dbo.MEDARBEIDER_KO'), 'IX_MEDARBEIDER_KO_BestillingGuid', 'IndexID') IS NULL
    CREATE INDEX IX_MEDARBEIDER_KO_BestillingGuid ON dbo.MEDARBEIDER_KO (BestillingGuid, JobbStatus);
GO

-- Én ventende jobb per bestilling. Jobben leser bestillingen når den kjører, så flere lagringer på rad gir bare én synk.
CREATE OR ALTER PROCEDURE dbo.MedarbeiderLeggIKo
    @Fellesraad nvarchar(20),
    @BestillingGuid nvarchar(40),
    @TidligereRessurser nvarchar(max) = NULL,
    @OpprettetAv nvarchar(100) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF NULLIF(LTRIM(RTRIM(@Fellesraad)), N'') IS NULL OR NULLIF(LTRIM(RTRIM(@BestillingGuid)), N'') IS NULL
        THROW 50001, 'Fellesråd eller bestilling mangler.', 1;

    DECLARE @Ressurser nvarchar(max) = ISNULL(@TidligereRessurser, N''), @Id int, @Naa datetime2 = SYSUTCDATETIME();

    BEGIN TRAN;

    -- Jobber som ikke ble ferdige: ta med ressursene derfra, ellers blir de liggende i Medarbeideren.
    DECLARE @Aapne TABLE (Id int PRIMARY KEY, JobbStatus int, Ressurser nvarchar(max));
    INSERT @Aapne
    SELECT Id, JobbStatus, TidligereRessurser
    FROM dbo.MEDARBEIDER_KO WITH (UPDLOCK, HOLDLOCK)
    WHERE BestillingGuid = @BestillingGuid
      AND (JobbStatus IN (0, 3) OR (JobbStatus = 1 AND ReservertTilUtc <= @Naa));

    SELECT @Ressurser = @Ressurser + N';' + Ressurser FROM @Aapne WHERE Ressurser <> N'';
    SELECT @Id = MAX(Id) FROM @Aapne WHERE JobbStatus = 0;

    UPDATE dbo.MEDARBEIDER_KO
       SET JobbStatus = 5, Reservasjon = NULL, ReservertTilUtc = NULL, AvsluttetUtc = @Naa
     WHERE Id IN (SELECT Id FROM @Aapne WHERE JobbStatus <> 0);

    IF @Id IS NULL
        INSERT dbo.MEDARBEIDER_KO (Fellesraad, BestillingGuid, TidligereRessurser, OpprettetAv)
        VALUES (@Fellesraad, @BestillingGuid, @Ressurser, @OpprettetAv);
    ELSE
        UPDATE dbo.MEDARBEIDER_KO
           SET Fellesraad = @Fellesraad, TidligereRessurser = @Ressurser, OpprettetAv = @OpprettetAv,
               Forsok = 0, NesteForsokUtc = NULL
         WHERE Id = @Id;

    COMMIT;
END;
GO

-- Tar neste jobb. To jobber for samme bestilling kjøres aldri samtidig.
CREATE OR ALTER PROCEDURE dbo.MedarbeiderReserverNeste
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

    DECLARE @Naa datetime2 = SYSUTCDATETIME();

    ;WITH Neste AS (
        SELECT TOP (1) *
        FROM dbo.MEDARBEIDER_KO k WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
        WHERE JobbStatus = 0
          AND (NesteForsokUtc IS NULL OR NesteForsokUtc <= @Naa)
          AND NOT EXISTS (SELECT 1 FROM dbo.MEDARBEIDER_KO p
                          WHERE p.BestillingGuid = k.BestillingGuid AND p.JobbStatus = 1 AND p.ReservertTilUtc > @Naa)
        ORDER BY Id
    )
    UPDATE Neste
       SET JobbStatus = 1,
           Reservasjon = NEWID(),
           ReservertTilUtc = DATEADD(minute, 15, @Naa),
           Forsok = Forsok + 1,
           NesteForsokUtc = NULL,
           Feilmelding = NULL,
           VarsletUtc = NULL
    OUTPUT inserted.Id, inserted.Fellesraad, inserted.BestillingGuid, inserted.TidligereRessurser, inserted.Reservasjon;
END;
GO

-- @Resultat: 2 fullført, 3 feilet, 4 ikke noe å synke.
-- Feil som trygt kan prøves på nytt, får tre forsøk med noen minutters mellomrom.
CREATE OR ALTER PROCEDURE dbo.MedarbeiderAvsluttJobb
    @Id int,
    @Reservasjon uniqueidentifier,
    @Resultat int,
    @KanProvesIgjen bit = 0,
    @Feilmelding nvarchar(max) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Bestilling nvarchar(40), @Ressurser nvarchar(max), @NyereId int, @Naa datetime2 = SYSUTCDATETIME();

    BEGIN TRAN;

    SELECT @Bestilling = BestillingGuid, @Ressurser = TidligereRessurser
    FROM dbo.MEDARBEIDER_KO WITH (UPDLOCK, HOLDLOCK)
    WHERE Id = @Id AND JobbStatus = 1 AND Reservasjon = @Reservasjon;

    IF @Bestilling IS NOT NULL
    BEGIN
        -- Er bestillingen lagret på nytt i mellomtiden, tar den nye jobben over etter en feil.
        IF @Resultat = 3
            SELECT @NyereId = MAX(Id) FROM dbo.MEDARBEIDER_KO WITH (UPDLOCK, HOLDLOCK)
            WHERE BestillingGuid = @Bestilling AND JobbStatus = 0;

        IF @NyereId IS NOT NULL
            UPDATE dbo.MEDARBEIDER_KO
               SET TidligereRessurser = ISNULL(TidligereRessurser, N'') + N';' + ISNULL(@Ressurser, N'')
             WHERE Id = @NyereId;

        UPDATE dbo.MEDARBEIDER_KO
           SET JobbStatus = CASE WHEN @NyereId IS NOT NULL THEN 5
                                 WHEN @Resultat = 3 AND @KanProvesIgjen = 1 AND Forsok < 3 THEN 0
                                 ELSE @Resultat END,
               NesteForsokUtc = CASE WHEN @NyereId IS NULL AND @Resultat = 3 AND @KanProvesIgjen = 1 AND Forsok < 3
                                     THEN DATEADD(minute, 2 * Forsok, @Naa) END,
               Reservasjon = NULL,
               ReservertTilUtc = NULL,
               AvsluttetUtc = @Naa,
               Feilmelding = @Feilmelding
         WHERE Id = @Id;
    END;

    COMMIT;
    SELECT CONVERT(bit, CASE WHEN @Bestilling IS NULL THEN 0 ELSE 1 END) AS oppdatert;
END;
GO

---------------------------------------------------------------- E-postvarsel og oppfølging

CREATE OR ALTER PROCEDURE dbo.MedarbeiderHentVarsler
AS
BEGIN
    SET NOCOUNT ON;

    SELECT TOP (50) Id, Fellesraad, BestillingGuid, JobbStatus, Forsok, OpprettetUtc
    FROM dbo.MEDARBEIDER_KO
    WHERE VarsletUtc IS NULL
      AND (JobbStatus = 3 OR (JobbStatus = 1 AND ReservertTilUtc <= SYSUTCDATETIME()))
    ORDER BY Id;
END;
GO

CREATE OR ALTER PROCEDURE dbo.MedarbeiderSettVarslet
    @Id int,
    @Forsok int
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE dbo.MEDARBEIDER_KO
       SET VarsletUtc = SYSUTCDATETIME()
     WHERE Id = @Id AND Forsok = @Forsok AND VarsletUtc IS NULL;
END;
GO

CREATE OR ALTER PROCEDURE dbo.MedarbeiderOppfolging
AS
BEGIN
    SET NOCOUNT ON;

    SELECT Id, Fellesraad, BestillingGuid, OpprettetAv, OpprettetUtc, JobbStatus, Forsok, NesteForsokUtc, ReservertTilUtc, Feilmelding
    FROM dbo.MEDARBEIDER_KO
    WHERE JobbStatus = 3
       OR (JobbStatus = 1 AND ReservertTilUtc <= SYSUTCDATETIME())
       OR (JobbStatus = 0 AND Forsok > 0)
    ORDER BY Id;
END;
GO

-- Kjør en feilet jobb på nytt. Sjekk først i Medarbeideren om avtalen alt finnes, hvis feilen kom ved oppretting.
CREATE OR ALTER PROCEDURE dbo.MedarbeiderProvIgjen
    @Id int
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE dbo.MEDARBEIDER_KO
       SET JobbStatus = 0, Forsok = 0, NesteForsokUtc = SYSUTCDATETIME(), Reservasjon = NULL, ReservertTilUtc = NULL
     WHERE Id = @Id
       AND (JobbStatus = 3 OR (JobbStatus = 1 AND ReservertTilUtc <= SYSUTCDATETIME()));

    SELECT @@ROWCOUNT AS satt_tilbake;
END;
GO
