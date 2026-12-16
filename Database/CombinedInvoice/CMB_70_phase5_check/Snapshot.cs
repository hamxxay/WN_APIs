using System.Text;
using Microsoft.Data.SqlClient;

/// <summary>
/// Whole-database safety net for the Phase 5 tests on SAC400, which go through the real API and so write to many tables.
///   Take:    copies every table the application can write (dbo.WN_* tables, the tables the WN_* procedures, functions, views and
///            triggers use, and the tables the C# code names) into the schema cmb70bak, and records a fingerprint (rows, sum and XOR of
///            BINARY_CHECKSUM) of EVERY table in the database.
///   Restore: puts each copied table back to its copy, row by row on its key (rows the test added are deleted, rows it changed are
///            written back, rows it deleted are inserted again with their own ids), with the table's triggers off while it runs, so the
///            restore itself writes no audit rows. The triggers that were on are switched on again.
///   Verify:  every copied table equals its copy exactly (both EXCEPTs empty, same row count); every other table has its fingerprint.
///            dbo.WN_AuditLog is the one table left as it is: its new rows are the true record of the test (as in every earlier check).
///   Drop:    removes the schema cmb70bak.
/// The copy and the fingerprints live in the database, so a run that stopped half way is put back with "restore".
/// Identity values are not reseeded: the ids the test used stay unused, as in every earlier check.
/// </summary>
public sealed class DbSnapshot
{
    public const string Bak = "cmb70bak";
    /// <summary>Not copied (too big, or only written by the door machines): fingerprint only.</summary>
    static readonly HashSet<string> NotCopied = new(StringComparer.OrdinalIgnoreCase) { "WN_AuditLog", "WN_HIK_Events", "WN_HIK_SyncLog" };
    /// <summary>Left as the test leaves it.</summary>
    public static readonly HashSet<string> Kept = new(StringComparer.OrdinalIgnoreCase) { "WN_AuditLog" };

    readonly string _cs;
    readonly Action<string> _log;
    public DbSnapshot(string cs, Action<string> log) { _cs = cs; _log = log; }

    async Task<SqlConnection> Open()
    {
        var c = new SqlConnection(_cs);
        await c.OpenAsync();
        await using var set = new SqlCommand("SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET ARITHABORT ON; SET CONCAT_NULL_YIELDS_NULL ON;", c);
        await set.ExecuteNonQueryAsync();
        return c;
    }
    async Task<int> Exec(SqlConnection c, string sql, int timeout = 600)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = timeout };
        return await cmd.ExecuteNonQueryAsync();
    }
    async Task<object?> Scalar(SqlConnection c, string sql)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 600 };
        var r = await cmd.ExecuteScalarAsync();
        return r is DBNull ? null : r;
    }
    async Task<List<string>> Strings(SqlConnection c, string sql)
    {
        var l = new List<string>();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 600 };
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) l.Add(r.GetString(0));
        return l;
    }
    static string Q(string name) => "[" + name.Replace("]", "]]") + "]";

    public async Task<bool> ExistsAsync()
    {
        await using var c = await Open();
        return Convert.ToInt32(await Scalar(c, $"SELECT COUNT(*) FROM sys.schemas WHERE name = N'{Bak}'")) > 0;
    }

    const string FingerprintSql = @"
DECLARE @s NVARCHAR(MAX), @sc SYSNAME, @n SYSNAME;
DECLARE c CURSOR LOCAL FAST_FORWARD FOR
    SELECT s.name, t.name FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name <> N'cmb70bak' AND t.is_ms_shipped = 0;
OPEN c; FETCH NEXT FROM c INTO @sc, @n;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @s = N'SELECT @sc, @n, COUNT_BIG(*), SUM(CAST(BINARY_CHECKSUM(*) AS BIGINT)), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM ' + QUOTENAME(@sc) + N'.' + QUOTENAME(@n) + N' WITH (NOLOCK)';
    BEGIN TRY
        INSERT INTO {0} (SchemaName, TableName, Rows_, SumCk, XorCk) EXEC sp_executesql @s, N'@sc SYSNAME, @n SYSNAME', @sc, @n;
    END TRY
    BEGIN CATCH
        SET @s = N'SELECT @sc, @n, COUNT_BIG(*), NULL, NULL FROM ' + QUOTENAME(@sc) + N'.' + QUOTENAME(@n) + N' WITH (NOLOCK)';
        INSERT INTO {0} (SchemaName, TableName, Rows_, SumCk, XorCk) EXEC sp_executesql @s, N'@sc SYSNAME, @n SYSNAME', @sc, @n;
    END CATCH
    FETCH NEXT FROM c INTO @sc, @n;
END
CLOSE c; DEALLOCATE c;";

    /// <summary>The tables to copy: dbo.WN_*, the tables WN_* modules (and the modules the C# code names, and triggers on WN_* tables) use, and the tables the C# code names.</summary>
    async Task<List<string>> UniverseAsync(SqlConnection c, IEnumerable<string> csNames)
    {
        await Exec(c, "IF OBJECT_ID('tempdb..#cs') IS NOT NULL DROP TABLE #cs; CREATE TABLE #cs (n SYSNAME PRIMARY KEY);");
        foreach (var chunk in csNames.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(500))
            await Exec(c, "INSERT INTO #cs (n) VALUES " + string.Join(",", chunk.Select(n => "(N'" + n.Replace("'", "''") + "')")) + ";");
        var all = await Strings(c, @"
;WITH mods AS (
    SELECT o.object_id FROM sys.objects o
    WHERE o.type IN ('P','FN','IF','TF','V','TR')
      AND (o.name LIKE 'WN[_]%' OR o.name IN (SELECT n FROM #cs) OR (o.type = 'TR' AND OBJECT_NAME(o.parent_object_id) LIKE 'WN[_]%'))),
u AS (
    SELECT t.object_id FROM sys.tables t WHERE t.schema_id = 1 AND (t.name LIKE 'WN[_]%' OR t.name IN (SELECT n FROM #cs))
    UNION SELECT d.referenced_id FROM sys.sql_expression_dependencies d JOIN mods m ON m.object_id = d.referencing_id
          JOIN sys.tables t ON t.object_id = d.referenced_id AND t.schema_id = 1)
SELECT t.name FROM u JOIN sys.tables t ON t.object_id = u.object_id WHERE t.is_ms_shipped = 0 ORDER BY t.name;");
        return all.Where(n => !NotCopied.Contains(n)).ToList();
    }

    public async Task TakeAsync(IEnumerable<string> csNames)
    {
        await using var c = await Open();
        if (Convert.ToInt32(await Scalar(c, $"SELECT COUNT(*) FROM sys.schemas WHERE name = N'{Bak}'")) > 0)
            throw new InvalidOperationException($"Schema {Bak} already exists: a run stopped half way. Run 'restore' first.");
        var tables = await UniverseAsync(c, csNames);
        await Exec(c, $"EXEC (N'CREATE SCHEMA {Bak} AUTHORIZATION dbo');");
        await Exec(c, $"CREATE TABLE {Bak}.__tables (TableName SYSNAME PRIMARY KEY); CREATE TABLE {Bak}.__fp (SchemaName SYSNAME, TableName SYSNAME, Rows_ BIGINT, SumCk BIGINT, XorCk INT, PRIMARY KEY (SchemaName, TableName)); CREATE TABLE {Bak}.__triggers (TableName SYSNAME, TriggerName SYSNAME, PRIMARY KEY (TableName, TriggerName));");
        long rows = 0;
        foreach (var t in tables)
        {
            await Exec(c, $"SELECT * INTO {Bak}.{Q(t)} FROM dbo.{Q(t)} WITH (TABLOCK); INSERT INTO {Bak}.__tables VALUES (N'{t.Replace("'", "''")}');");
            rows += Convert.ToInt64(await Scalar(c, $"SELECT COUNT_BIG(*) FROM {Bak}.{Q(t)}"));
        }
        await Exec(c, string.Format(FingerprintSql, $"{Bak}.__fp"));
        int fps = Convert.ToInt32(await Scalar(c, $"SELECT COUNT(*) FROM {Bak}.__fp"));
        _log($"snapshot: {tables.Count} tables copied ({rows:N0} rows) into {Bak}; fingerprints of {fps} tables");
    }

    sealed record Col(string Name, bool Identity, bool Computed, int TypeId, string TypeName);

    async Task<List<Col>> ColumnsAsync(SqlConnection c, string table)
    {
        var l = new List<Col>();
        await using var cmd = new SqlCommand(@"SELECT c.name, c.is_identity, c.is_computed, c.system_type_id, TYPE_NAME(c.user_type_id)
            FROM sys.columns c WHERE c.object_id = OBJECT_ID(@t) ORDER BY c.column_id", c);
        cmd.Parameters.AddWithValue("@t", "dbo." + Q(table));
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) l.Add(new Col(r.GetString(0), r.GetBoolean(1), r.GetBoolean(2), r.GetByte(3), r.GetString(4)));
        return l;
    }
    async Task<List<string>> KeyAsync(SqlConnection c, string table)
    {
        await using var cmd = new SqlCommand(@"
            SELECT TOP 1 WITH TIES STUFF((SELECT N',' + col.name FROM sys.index_columns ic JOIN sys.columns col ON col.object_id = ic.object_id AND col.column_id = ic.column_id
                                          WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 ORDER BY ic.key_ordinal FOR XML PATH('')), 1, 1, N'')
            FROM sys.indexes i WHERE i.object_id = OBJECT_ID(@t) AND i.is_unique = 1 AND i.has_filter = 0 AND i.is_disabled = 0
            ORDER BY CASE WHEN i.is_primary_key = 1 THEN 0 ELSE 1 END, i.index_id", c);
        cmd.Parameters.AddWithValue("@t", "dbo." + Q(table));
        var k = await cmd.ExecuteScalarAsync() as string;
        return string.IsNullOrEmpty(k) ? new List<string>() : k.Split(',').ToList();
    }
    /// <summary>A comparable expression for a column (text, ntext, image and xml cannot be compared as they are); null for rowversion.</summary>
    static string? Cmp(string alias, Col col) => col.TypeId switch
    {
        189 => null,                                                  // rowversion: never the same after a copy
        35 => $"CAST({alias}.{Q(col.Name)} AS VARCHAR(MAX))",          // text
        99 => $"CAST({alias}.{Q(col.Name)} AS NVARCHAR(MAX))",         // ntext
        34 => $"CAST({alias}.{Q(col.Name)} AS VARBINARY(MAX))",        // image
        241 => $"CAST({alias}.{Q(col.Name)} AS NVARCHAR(MAX))",        // xml
        _ when col.TypeName is "geography" or "geometry" or "hierarchyid" => $"CAST({alias}.{Q(col.Name)} AS VARBINARY(MAX))",
        _ => $"{alias}.{Q(col.Name)}"
    };

    /// <summary>Copied tables that differ from their copy (no change made).</summary>
    public async Task<List<string>> ChangedAsync()
    {
        await using var c = await Open();
        var changed = new List<string>();
        foreach (var t in await Strings(c, $"SELECT TableName FROM {Bak}.__tables ORDER BY TableName"))
            if (await DiffersAsync(c, t)) changed.Add(t);
        return changed;
    }
    async Task<bool> DiffersAsync(SqlConnection c, string t)
    {
        var cols = await ColumnsAsync(c, t);
        string a = string.Join(", ", cols.Select(x => Cmp("x", x)).Where(x => x != null));
        string sql = $@"SELECT CASE WHEN (SELECT COUNT_BIG(*) FROM dbo.{Q(t)}) <> (SELECT COUNT_BIG(*) FROM {Bak}.{Q(t)})
                     OR EXISTS (SELECT {a} FROM dbo.{Q(t)} x EXCEPT SELECT {a} FROM {Bak}.{Q(t)} x)
                     OR EXISTS (SELECT {a} FROM {Bak}.{Q(t)} x EXCEPT SELECT {a} FROM dbo.{Q(t)} x) THEN 1 ELSE 0 END";
        return Convert.ToInt32(await Scalar(c, sql)) == 1;
    }

    /// <summary>Puts every changed copied table back. Returns the tables it changed.</summary>
    public async Task<List<string>> RestoreAsync()
    {
        await using var c = await Open();
        // Phase5 test 21 adds this CHECK constraint for a moment; if a run stopped while it was there, take it away first.
        await using (var drop = new SqlCommand("IF OBJECT_ID(N'dbo.CK_cmb70_force_failure', N'C') IS NOT NULL ALTER TABLE dbo.WN_InvoiceBookings DROP CONSTRAINT CK_cmb70_force_failure;", c))
            await drop.ExecuteNonQueryAsync();
        var changed = new List<string>();
        foreach (var t in await Strings(c, $"SELECT TableName FROM {Bak}.__tables ORDER BY TableName"))
            if (await DiffersAsync(c, t)) changed.Add(t);
        if (changed.Count == 0) { _log("restore: nothing changed"); return changed; }
        _log("restore: changed tables: " + string.Join(", ", changed));

        // Triggers off on the changed tables (their enabled triggers are saved first, so a stop half way can switch them on again).
        foreach (var t in changed)
        {
            await Exec(c, $@"INSERT INTO {Bak}.__triggers (TableName, TriggerName)
                SELECT N'{t.Replace("'", "''")}', tr.name FROM sys.triggers tr WHERE tr.parent_id = OBJECT_ID(N'dbo.{Q(t).Replace("'", "''")}') AND tr.is_disabled = 0
                AND NOT EXISTS (SELECT 1 FROM {Bak}.__triggers x WHERE x.TableName = N'{t.Replace("'", "''")}' AND x.TriggerName = tr.name);");
            await Exec(c, $"DISABLE TRIGGER ALL ON dbo.{Q(t)};");
        }

        var plans = new Dictionary<string, (List<string> Ins, string? Upd, string Del)>();
        foreach (var t in changed)
        {
            var cols = await ColumnsAsync(c, t);
            var key = await KeyAsync(c, t);
            var writable = cols.Where(x => !x.Computed && x.TypeId != 189).ToList();
            bool identity = cols.Any(x => x.Identity);
            string list = string.Join(", ", writable.Select(x => Q(x.Name)));
            string on = string.Join(" AND ", key.Select(k => $"b.{Q(k)} = t.{Q(k)}"));
            string idOn = identity ? $"SET IDENTITY_INSERT dbo.{Q(t)} ON; " : "";
            string idOff = identity ? $" SET IDENTITY_INSERT dbo.{Q(t)} OFF;" : "";
            if (key.Count == 0)
            {
                // No key: the whole table goes back.
                plans[t] = (new List<string> { $"{idOn}INSERT INTO dbo.{Q(t)} ({list}) SELECT {list} FROM {Bak}.{Q(t)};{idOff}" }, null, $"DELETE FROM dbo.{Q(t)};");
                continue;
            }
            var upd = writable.Where(x => !key.Contains(x.Name, StringComparer.OrdinalIgnoreCase) && !x.Identity).ToList();
            string cmpT = string.Join(", ", cols.Select(x => Cmp("t", x)).Where(x => x != null));
            string cmpB = string.Join(", ", cols.Select(x => Cmp("b", x)).Where(x => x != null));
            string? updSql = upd.Count == 0 ? null
                : $"UPDATE t SET {string.Join(", ", upd.Select(x => $"{Q(x.Name)} = b.{Q(x.Name)}"))} FROM dbo.{Q(t)} t JOIN {Bak}.{Q(t)} b ON {on} WHERE EXISTS (SELECT {cmpT} EXCEPT SELECT {cmpB});";
            string ins = $"{idOn}INSERT INTO dbo.{Q(t)} ({list}) SELECT {string.Join(", ", writable.Select(x => "b." + Q(x.Name)))} FROM {Bak}.{Q(t)} b WHERE NOT EXISTS (SELECT 1 FROM dbo.{Q(t)} t WHERE {on});{idOff}";
            string del = $"DELETE t FROM dbo.{Q(t)} t WHERE NOT EXISTS (SELECT 1 FROM {Bak}.{Q(t)} b WHERE {on});";
            plans[t] = (new List<string> { ins }, updSql, del);
        }

        // Passes: delete what the test added (children first, by retrying), write back what it changed, insert what it deleted.
        // A statement stopped by a foreign key or a unique key is tried again in the next pass, after the others have run.
        var pending = new HashSet<string>(changed);
        var lastErrors = new Dictionary<string, string>();
        for (int pass = 1; pass <= 12 && pending.Count > 0; pass++)
        {
            foreach (var t in changed.Where(pending.Contains).ToList())
            {
                var p = plans[t];
                try
                {
                    await Exec(c, p.Del);
                    if (p.Upd != null) await Exec(c, p.Upd);
                    foreach (var s in p.Ins) await Exec(c, s);
                    if (!await DiffersAsync(c, t)) { pending.Remove(t); lastErrors.Remove(t); }
                }
                catch (SqlException ex)
                {
                    lastErrors[t] = ex.Message;
                    try { await Exec(c, $"IF OBJECTPROPERTY(OBJECT_ID(N'dbo.{Q(t).Replace("'", "''")}'), 'TableHasIdentity') = 1 SET IDENTITY_INSERT dbo.{Q(t)} OFF;"); } catch (SqlException) { }
                }
            }
        }
        await EnableTriggersAsync(c);
        foreach (var t in pending) _log($"restore: COULD NOT put back {t}: {(lastErrors.TryGetValue(t, out var e) ? e : "still differs")}");
        return changed;
    }

    async Task EnableTriggersAsync(SqlConnection c)
    {
        var rows = new List<(string T, string Tr)>();
        await using (var cmd = new SqlCommand($"SELECT TableName, TriggerName FROM {Bak}.__triggers", c))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) rows.Add((r.GetString(0), r.GetString(1)));
        foreach (var (t, tr) in rows) await Exec(c, $"ENABLE TRIGGER {Q(tr)} ON dbo.{Q(t)};");
        await Exec(c, $"DELETE FROM {Bak}.__triggers;");
    }

    /// <summary>Every copied table equals its copy; every other table (but the kept ones) has its fingerprint. Returns the differences.</summary>
    public async Task<List<string>> VerifyAsync()
    {
        await using var c = await Open();
        var diffs = new List<string>();
        var copied = await Strings(c, $"SELECT TableName FROM {Bak}.__tables ORDER BY TableName");
        foreach (var t in copied) if (await DiffersAsync(c, t)) diffs.Add($"dbo.{t} differs from its copy");
        await Exec(c, "IF OBJECT_ID('tempdb..#fp') IS NOT NULL DROP TABLE #fp; CREATE TABLE #fp (SchemaName SYSNAME, TableName SYSNAME, Rows_ BIGINT, SumCk BIGINT, XorCk INT);");
        await Exec(c, string.Format(FingerprintSql, "#fp"));
        var set = new HashSet<string>(copied, StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new SqlCommand($@"
            SELECT COALESCE(a.SchemaName, b.SchemaName) + N'.' + COALESCE(a.TableName, b.TableName),
                   CONCAT(a.Rows_, N'/', a.SumCk, N'/', a.XorCk, N' -> ', b.Rows_, N'/', b.SumCk, N'/', b.XorCk)
            FROM {Bak}.__fp a FULL JOIN #fp b ON b.SchemaName = a.SchemaName AND b.TableName = a.TableName
            WHERE a.TableName IS NULL OR b.TableName IS NULL OR a.Rows_ <> b.Rows_ OR ISNULL(a.SumCk, 0) <> ISNULL(b.SumCk, 0) OR ISNULL(a.XorCk, 0) <> ISNULL(b.XorCk, 0)", c) { CommandTimeout = 600 })
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
            {
                string name = r.GetString(0), what = r.GetString(1);
                string bare = name.StartsWith("dbo.") ? name[4..] : name;
                if (name.StartsWith("dbo.") && (set.Contains(bare) || Kept.Contains(bare))) continue;
                diffs.Add($"{name} fingerprint {what}");
            }
        return diffs;
    }

    public async Task DropAsync()
    {
        await using var c = await Open();
        await EnableTriggersAsync(c);
        foreach (var t in await Strings(c, $"SELECT t.name FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = N'{Bak}'"))
            await Exec(c, $"DROP TABLE {Bak}.{Q(t)};");
        await Exec(c, $"DROP SCHEMA {Bak};");
        _log($"snapshot: schema {Bak} dropped");
    }
}
