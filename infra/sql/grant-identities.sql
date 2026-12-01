/*
  Grants the two managed identities their rights in the drive database.
  Bicep can not do this: database users are data-plane objects.

  Run it connected to the DRIVE DATABASE (not master) as the SQL server's Entra admin.
  Replace the four values below with the deployment outputs
  (apiIdentityName, apiIdentityClientId, opsIdentityName, opsIdentityClientId).

  The user is created from the identity's client id as a SID instead of FROM EXTERNAL PROVIDER, so
  the server does not need Microsoft Graph permissions to look the identity up. Safe to run again.

  A good result: no error, and the final SELECT lists both users with these roles:
    api identity: db_datareader, db_datawriter
    ops identity: db_ddladmin, db_datareader, db_datawriter
*/

DECLARE @apiName sysname = N'<API_IDENTITY_NAME>';
DECLARE @apiClientId uniqueidentifier = '<API_IDENTITY_CLIENT_ID>';
DECLARE @opsName sysname = N'<OPS_IDENTITY_NAME>';
DECLARE @opsClientId uniqueidentifier = '<OPS_IDENTITY_CLIENT_ID>';

DECLARE @sql nvarchar(max);

IF DATABASE_PRINCIPAL_ID(@apiName) IS NULL
BEGIN
    SET @sql = N'CREATE USER ' + QUOTENAME(@apiName)
             + N' WITH SID = ' + CONVERT(nvarchar(34), CONVERT(varbinary(16), @apiClientId), 1)
             + N', TYPE = E;';
    EXEC sys.sp_executesql @sql;
END;

IF DATABASE_PRINCIPAL_ID(@opsName) IS NULL
BEGIN
    SET @sql = N'CREATE USER ' + QUOTENAME(@opsName)
             + N' WITH SID = ' + CONVERT(nvarchar(34), CONVERT(varbinary(16), @opsClientId), 1)
             + N', TYPE = E;';
    EXEC sys.sp_executesql @sql;
END;

-- The API reads and writes rows. It never changes the schema.
SET @sql = N'ALTER ROLE db_datareader ADD MEMBER ' + QUOTENAME(@apiName) + N';'
         + N'ALTER ROLE db_datawriter ADD MEMBER ' + QUOTENAME(@apiName) + N';';
EXEC sys.sp_executesql @sql;

-- The ops identity runs migrations (schema changes) and the sweep (row changes).
SET @sql = N'ALTER ROLE db_ddladmin ADD MEMBER ' + QUOTENAME(@opsName) + N';'
         + N'ALTER ROLE db_datareader ADD MEMBER ' + QUOTENAME(@opsName) + N';'
         + N'ALTER ROLE db_datawriter ADD MEMBER ' + QUOTENAME(@opsName) + N';';
EXEC sys.sp_executesql @sql;

SELECT m.name AS member, r.name AS role_name
FROM sys.database_role_members AS rm
JOIN sys.database_principals AS r ON r.principal_id = rm.role_principal_id
JOIN sys.database_principals AS m ON m.principal_id = rm.member_principal_id
WHERE m.name IN (@apiName, @opsName)
ORDER BY m.name, r.name;
