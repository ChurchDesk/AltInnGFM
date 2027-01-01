-- Retter DGM_LOGG når tabellen er laget uten LoggGuid, Program og Av. Kan kjøres flere ganger.
-- Ingen rader slettes. Kjøres på G6_Logg.
USE [G6_Logg]
GO
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

IF COL_LENGTH('dbo.DGM_LOGG', 'LoggGuid') IS NULL
    ALTER TABLE dbo.DGM_LOGG ADD LoggGuid uniqueidentifier NOT NULL
        CONSTRAINT DF_DGM_LOGG_LoggGuid DEFAULT NEWID();
IF COL_LENGTH('dbo.DGM_LOGG', 'Program') IS NULL
    ALTER TABLE dbo.DGM_LOGG ADD Program nvarchar(100) NULL;
IF COL_LENGTH('dbo.DGM_LOGG', 'Av') IS NULL
    ALTER TABLE dbo.DGM_LOGG ADD Av nvarchar(100) NULL;

-- Noen loggrader, for eksempel type 500, har ingen hendelses-ID.
IF COLUMNPROPERTY(OBJECT_ID('dbo.DGM_LOGG'), 'HendelseId', 'AllowsNull') = 0
    ALTER TABLE dbo.DGM_LOGG ALTER COLUMN HendelseId nvarchar(40) NULL;
GO

-- Kontroll: LoggGuid, HendelseId, Program og Av skal være med, og HendelseId skal tillate NULL.
SELECT name AS Kolonne, TYPE_NAME(user_type_id) AS Type, is_nullable AS TillaterNull
FROM sys.columns WHERE object_id = OBJECT_ID('dbo.DGM_LOGG') ORDER BY column_id;
GO
