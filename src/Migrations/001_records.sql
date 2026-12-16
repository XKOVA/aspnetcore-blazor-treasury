SET XACT_ABORT ON;
BEGIN TRANSACTION;
DECLARE @lock int;
EXEC @lock = sys.sp_getapplock @Resource = N'treasury/migration/001', @LockMode = 'Exclusive',
    @LockOwner = 'Transaction', @LockTimeout = 10000;
IF @lock < 0 THROW 51000, 'Migration lock unavailable.', 1;
IF OBJECT_ID(N'dbo.treasury_records_v1',N'U') IS NULL
BEGIN
    CREATE TABLE dbo.treasury_records_v1 (
        bucket varchar(48) COLLATE Latin1_General_100_BIN2 NOT NULL,
        locator binary(32) NOT NULL,
        payload varbinary(max) NOT NULL CHECK (DATALENGTH(payload) >= 28),
        retain_until datetime2(7) NOT NULL,
        PRIMARY KEY (bucket, locator)
    );
    CREATE INDEX wallet_retention ON dbo.treasury_records_v1 (retain_until);
END;
COMMIT TRANSACTION;
