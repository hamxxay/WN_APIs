using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

// OPT_00 equivalence harness (plan: Tasks/sp_api_optimization_plan.md, step 0.3). SAC400 ONLY.
//
// For each case it runs an "old" side (the SQL exactly as the C# sends it today, or an old procedure) and a "new" side (the new
// procedure) with the same parameters, and proves they behave the same: same result sets (column names, types, rows, order), same
// rows affected, same error, and for a write the same rows written. Each side runs inside its own transaction that is ALWAYS
// rolled back, so nothing is kept. Values are never printed: a difference names the result set, row and column only.
//
// Usage: dotnet run -- <appsettings.Development.json> <case file or folder> [more case files...]
// Exit code: 0 when every case met its expectation, 1 when one did not, 2 when the run was refused.

if (args.Length < 2)
{
    Console.WriteLine("Usage: dotnet run -- <appsettings.Development.json> <case file or folder> [more...]");
    return 2;
}
var settings = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = settings.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
var csb = new SqlConnectionStringBuilder(cs);
if (!string.Equals(csb.InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to run: this harness runs statements that write (always rolled back), on SAC400 only.");
    return 2;
}

var caseFiles = new List<string>();
foreach (var a in args.Skip(1))
{
    if (Directory.Exists(a)) caseFiles.AddRange(Directory.GetFiles(a, "*.json", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal));
    else if (File.Exists(a)) caseFiles.Add(a);
    else { Console.WriteLine($"Not found: {a}"); return 2; }
}

int met = 0, missed = 0, skipped = 0;
foreach (var file in caseFiles)
{
    Console.WriteLine($"== {Path.GetFileName(file)}");
    var doc = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
    foreach (var c in doc.RootElement.GetProperty("cases").EnumerateArray())
    {
        var tc = TestCase.From(c);
        var result = await Harness.RunCaseAsync(cs, tc);
        string verdict;
        if (result.Skipped != null) { skipped++; verdict = $"SKIP  {tc.Name}: {result.Skipped}"; }
        else
        {
            bool equal = result.Differences.Count == 0;
            bool ok = equal == (tc.Expect == "pass");
            if (ok) met++; else missed++;
            string what = equal ? "equivalent" : "differs";
            verdict = $"{(ok ? "PASS" : "FAIL")}  {tc.Name}: {what} over {result.Sets} parameter set(s)" + (tc.Expect == "fail" ? " (expected to differ)" : "");
        }
        Console.WriteLine(verdict);
        foreach (var d in result.Differences.Take(8)) Console.WriteLine($"        {d}");
        if (result.Differences.Count > 8) Console.WriteLine($"        ... and {result.Differences.Count - 8} more");
    }
}
Console.WriteLine();
Console.WriteLine($"{(missed == 0 ? "ALL PASS" : "FAILED")}: {met} met, {missed} not met, {skipped} skipped.");
return missed == 0 ? 0 : 1;

sealed record Param(string Name, SqlDbType Type, int? Size, byte? Precision, byte? Scale);

sealed class TestCase
{
    public string Name = "";
    public string Kind = "read";          // read | write
    public string Expect = "pass";        // pass | fail (fail is for the harness's own self-test)
    public List<string> Setup = new();    // session-only batches (# objects), run before both sides, outside the transaction
    public string? OldSql, OldProc, NewSql, NewProc;
    public List<Param> Params = new();
    public List<Dictionary<string, object?>> ParamSets = new();
    public string? ParamSql;              // real inputs: each row is a parameter set, columns named like the parameters (without @)
    public int MaxSets = 25;
    public bool Ordered;                  // compare rows in order (else as a multiset)
    public List<string> OrderKeys = new();// with Ordered: rows with the same values in these columns may come in any order (ties)
    public HashSet<string> Ignore = new(StringComparer.OrdinalIgnoreCase); // columns that differ by nature (identity, SYSDATETIME stamps)
    public string? Snapshot;              // write cases: reads back the rows written, inside the side's transaction
    public string? BeforeEachSide;        // a batch run before each side, outside its transaction (e.g. clear the session context)
    public string? Seed;                  // a batch run inside each side's transaction before it, so rolled back with it: sample rows
                                          // where SAC400 has none (fixed ids under IDENTITY_INSERT, so both sides see the same rows)
    public bool CheckRollback = true;     // off only for state a rollback cannot undo (session context); the case must say why
    public bool CompareRowsAffected = true; // off only when the C# never reads ExecuteNonQuery's count (a procedure with NOCOUNT ON returns -1)
    public bool NoTransaction;            // each side runs without the harness's transaction: only for a branch that writes nothing and runs
                                          // its own BEGIN / ROLLBACK (inside an outer transaction a procedure's ROLLBACK raises 266, the API's
                                          // call has none). Needs kind "write" and a snapshot, no seed: the state check fails the case if anything changed.

    public static TestCase From(JsonElement e)
    {
        var t = new TestCase { Name = e.GetProperty("name").GetString()! };
        if (e.TryGetProperty("kind", out var k)) t.Kind = k.GetString()!;
        if (e.TryGetProperty("expect", out var x)) t.Expect = x.GetString()!;
        if (e.TryGetProperty("setup", out var s))
            t.Setup = s.ValueKind == JsonValueKind.Array ? s.EnumerateArray().Select(b => b.GetString()!).ToList() : new() { s.GetString()! };
        var o = e.GetProperty("old"); var n = e.GetProperty("new");
        t.OldSql = o.TryGetProperty("sql", out var os) ? os.GetString() : null;
        t.OldProc = o.TryGetProperty("proc", out var op) ? op.GetString() : null;
        t.NewSql = n.TryGetProperty("sql", out var ns) ? ns.GetString() : null;
        t.NewProc = n.TryGetProperty("proc", out var np) ? np.GetString() : null;
        if (e.TryGetProperty("params", out var ps))
            foreach (var p in ps.EnumerateObject()) t.Params.Add(ParseType(p.Name, p.Value.GetString()!));
        if (e.TryGetProperty("paramSets", out var sets))
            foreach (var set in sets.EnumerateArray())
                t.ParamSets.Add(set.EnumerateObject().ToDictionary(p => Norm(p.Name), p => JsonValue(p.Value), StringComparer.OrdinalIgnoreCase));
        if (e.TryGetProperty("paramSql", out var psql)) t.ParamSql = psql.GetString();
        if (e.TryGetProperty("maxSets", out var ms)) t.MaxSets = ms.GetInt32();
        if (e.TryGetProperty("ordered", out var od)) t.Ordered = od.GetBoolean();
        if (e.TryGetProperty("orderKeys", out var ok)) t.OrderKeys = ok.EnumerateArray().Select(v => v.GetString()!).ToList();
        if (e.TryGetProperty("ignoreColumns", out var ig)) foreach (var v in ig.EnumerateArray()) t.Ignore.Add(v.GetString()!);
        if (e.TryGetProperty("snapshot", out var sn)) t.Snapshot = sn.GetString();
        if (e.TryGetProperty("compareRowsAffected", out var cra)) t.CompareRowsAffected = cra.GetBoolean();
        if (e.TryGetProperty("beforeEachSide", out var bes)) t.BeforeEachSide = bes.GetString();
        if (e.TryGetProperty("seed", out var sd)) t.Seed = sd.ValueKind == JsonValueKind.Array ? string.Join("\n", sd.EnumerateArray().Select(b => b.GetString())) : sd.GetString();
        if (e.TryGetProperty("checkRollback", out var chr)) t.CheckRollback = chr.GetBoolean();
        if (e.TryGetProperty("noTransaction", out var ntx)) t.NoTransaction = ntx.GetBoolean();
        if ((t.OldSql == null) == (t.OldProc == null) || (t.NewSql == null) == (t.NewProc == null))
            throw new InvalidOperationException($"Case '{t.Name}': give exactly one of sql / proc for old and for new.");
        if (t.Kind == "write" && t.Snapshot == null)
            throw new InvalidOperationException($"Case '{t.Name}': a write case needs a snapshot query that reads back the rows written.");
        if (t.NoTransaction && (t.Kind != "write" || !t.CheckRollback || t.Seed != null))
            throw new InvalidOperationException($"Case '{t.Name}': noTransaction needs kind write with a snapshot, the state check and no seed.");
        return t;
    }

    static string Norm(string name) => name.StartsWith('@') ? name : "@" + name;

    static object? JsonValue(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => v.TryGetInt64(out var l) ? l : v.GetDecimal(),
        _ => v.GetString(),
    };

    // "Int", "NVarChar(200)", "NVarChar(MAX)", "Decimal(18,2)", "DateTime2", "UniqueIdentifier" ...
    static Param ParseType(string name, string spec)
    {
        var m = Regex.Match(spec.Trim(), @"^(\w+)\s*(?:\(\s*(\w+)\s*(?:,\s*(\d+)\s*)?\))?$");
        if (!m.Success || !Enum.TryParse<SqlDbType>(m.Groups[1].Value, true, out var type))
            throw new InvalidOperationException($"Unknown parameter type '{spec}' for {name}.");
        int? size = null; byte? prec = null, scale = null;
        if (m.Groups[2].Success)
        {
            if (type is SqlDbType.Decimal) { prec = byte.Parse(m.Groups[2].Value); scale = m.Groups[3].Success ? byte.Parse(m.Groups[3].Value) : (byte)0; }
            else size = m.Groups[2].Value.Equals("MAX", StringComparison.OrdinalIgnoreCase) ? -1 : int.Parse(m.Groups[2].Value);
        }
        return new Param(Norm(name), type, size, prec, scale);
    }
}

sealed class ResultSet
{
    public List<string> Columns = new();   // "Name type"
    public List<string[]> Rows = new();
}

sealed class Outcome
{
    public List<ResultSet> Sets = new();
    public int RecordsAffected;
    public string? Error;                  // "number|message", compared but never printed
    public List<ResultSet> Snapshot = new();
}

sealed class CaseResult
{
    public int Sets;
    public string? Skipped;
    public List<string> Differences = new();
}

static class Harness
{
    public static async Task<CaseResult> RunCaseAsync(string cs, TestCase tc)
    {
        var res = new CaseResult();
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        foreach (var batch in tc.Setup) await Exec(conn, null, batch);

        foreach (var proc in new[] { tc.OldProc, tc.NewProc }.Where(p => p != null))
            if (!await ProcExists(conn, proc!)) { res.Skipped = $"procedure {proc} is not on this database yet"; return res; }

        var sets = new List<Dictionary<string, object?>>(tc.ParamSets);
        if (tc.ParamSql != null) sets.AddRange(await ReadParamSets(conn, tc.ParamSql, tc.MaxSets));
        if (sets.Count == 0) sets.Add(new(StringComparer.OrdinalIgnoreCase));
        res.Sets = sets.Count;

        for (int i = 0; i < sets.Count; i++)
        {
            var set = sets[i];
            string? before = tc.Kind == "write" && tc.CheckRollback ? await StateHash(conn, tc, set) : null;
            var oldOut = await RunSide(conn, tc, set, tc.OldSql, tc.OldProc);
            var newOut = await RunSide(conn, tc, set, tc.NewSql, tc.NewProc);
            foreach (var d in Compare(tc, oldOut, newOut)) res.Differences.Add($"set {i + 1}: {d}");
            if (before != null && before != await StateHash(conn, tc, set))
                res.Differences.Add($"set {i + 1}: the rows were not put back after the rollback");
        }
        return res;
    }

    static async Task<Outcome> RunSide(SqlConnection conn, TestCase tc, Dictionary<string, object?> set, string? sql, string? proc)
    {
        var o = new Outcome();
        if (tc.BeforeEachSide != null) await Exec(conn, null, tc.BeforeEachSide);
        await using var tx = tc.NoTransaction ? null : (SqlTransaction)await conn.BeginTransactionAsync();
        try
        {
            if (tc.Seed != null) await Exec(conn, tx, tc.Seed);
            await using (var cmd = Command(conn, tx, tc, set, sql, proc))
            {
                try
                {
                    await using var r = await cmd.ExecuteReaderAsync();
                    do o.Sets.Add(await Read(r, tc.Ignore)); while (await r.NextResultAsync());
                    await r.CloseAsync();
                    o.RecordsAffected = r.RecordsAffected;
                }
                catch (SqlException ex) { o.Error = $"{ex.Number}|{ex.Message}"; }
            }
            // An empty trailing set (a statement with no SELECT) is not a result set the API sees.
            o.Sets.RemoveAll(s => s.Columns.Count == 0);
            if (tc.Kind == "write" && (tx == null || tx.Connection != null))
            {
                await using var snap = Command(conn, tx, tc, set, tc.Snapshot, null);
                await using var r = await snap.ExecuteReaderAsync();
                do o.Snapshot.Add(await Read(r, tc.Ignore)); while (await r.NextResultAsync());
            }
        }
        finally
        {
            // Always rolled back. A procedure with XACT_ABORT may already have rolled it back (tx.Connection is then null).
            if (tx?.Connection != null) await tx.RollbackAsync();
            // A statement that committed and opened its own transaction leaves one behind: close it, so the next side starts clean.
            await Exec(conn, null, "IF @@TRANCOUNT > 0 ROLLBACK;");
        }
        return o;
    }

    static SqlCommand Command(SqlConnection conn, SqlTransaction? tx, TestCase tc, Dictionary<string, object?> set, string? sql, string? proc)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 180;
        if (proc != null) { cmd.CommandType = CommandType.StoredProcedure; cmd.CommandText = proc; }
        else cmd.CommandText = Interpolate(sql!, set);
        foreach (var p in tc.Params)
        {
            // Text SQL only gets the parameters it uses; a procedure gets them all.
            if (proc == null && !Regex.IsMatch(cmd.CommandText, Regex.Escape(p.Name) + @"\b", RegexOptions.IgnoreCase)) continue;
            var sp = new SqlParameter(p.Name, p.Type);
            if (p.Size != null) sp.Size = p.Size.Value;
            if (p.Precision != null) { sp.Precision = p.Precision.Value; sp.Scale = p.Scale ?? 0; }
            sp.Value = set.TryGetValue(p.Name, out var v) && v != null ? v : DBNull.Value;
            cmd.Parameters.Add(sp);
        }
        return cmd;
    }

    // C# today interpolates some values into the SQL text ($"... IN ({ids}) ... TOP ({limit})"). "{Name}" in an old sql is replaced by
    // the parameter's value as a literal, as the C# does. Numbers only: anything else is refused. "{q:Name}" is text with its quotes
    // doubled, for the few places the C# escapes user text into a '...' literal (GetQuotationResponsesAsync); the case writes the quotes.
    // "{v:Name}" is a VALUES list of number pairs, "(1, 2), (3, NULL)" (CustomInvoiceRepository.GetCustomerLocationsAsync); nothing else.
    static string Interpolate(string sql, Dictionary<string, object?> set) =>
        Regex.Replace(Regex.Replace(Regex.Replace(sql, @"\{v:(\w+)\}", m =>
            set.TryGetValue("@" + m.Groups[1].Value, out var t) && t is string s
                && Regex.IsMatch(s, @"^\(-?\d+, (-?\d+|NULL)\)(, \(-?\d+, (-?\d+|NULL)\))*$")
                ? s
                : throw new InvalidOperationException($"{{v:{m.Groups[1].Value}}} needs a list of number pairs.")), @"\{q:(\w+)\}", m =>
            set.TryGetValue("@" + m.Groups[1].Value, out var t) && t is string s
                ? s.Replace("'", "''")
                : throw new InvalidOperationException($"{{q:{m.Groups[1].Value}}} needs a text value.")), @"\{(\w+)\}", m =>
        {
            if (!set.TryGetValue("@" + m.Groups[1].Value, out var v) || v == null)
                throw new InvalidOperationException($"No value for {{{m.Groups[1].Value}}}.");
            return v switch
            {
                int or long or short or byte => Convert.ToString(v, CultureInfo.InvariantCulture)!,
                decimal d => d.ToString(CultureInfo.InvariantCulture),
                string s when Regex.IsMatch(s, @"^-?\d+(,-?\d+)*$") => s,   // an id list "1,2,3" (the API sends -1 for "no locations")
                _ => throw new InvalidOperationException($"{{{m.Groups[1].Value}}} must be a number or a list of numbers."),
            };
        });

    static async Task<ResultSet> Read(SqlDataReader r, HashSet<string> ignore)
    {
        var rs = new ResultSet();
        var keep = new List<int>();
        for (int c = 0; c < r.FieldCount; c++)
        {
            if (ignore.Contains(r.GetName(c))) continue;
            keep.Add(c);
            rs.Columns.Add($"{r.GetName(c)} {r.GetDataTypeName(c)}");
        }
        while (await r.ReadAsync())
        {
            var row = new string[keep.Count];
            for (int i = 0; i < keep.Count; i++) row[i] = Cell(r.GetValue(keep[i]));
            rs.Rows.Add(row);
        }
        return rs;
    }

    // Type and exact value, as the API would serialize it (a decimal keeps its scale: 1.50 is not 1.5).
    static string Cell(object v) => v switch
    {
        DBNull => "null",
        string s => "s:" + s,
        decimal d => "d:" + d.ToString(CultureInfo.InvariantCulture),
        double f => "f:" + f.ToString("R", CultureInfo.InvariantCulture),
        float f => "f:" + f.ToString("R", CultureInfo.InvariantCulture),
        DateTime t => "t:" + t.ToString("o", CultureInfo.InvariantCulture),
        DateTimeOffset t => "o:" + t.ToString("o", CultureInfo.InvariantCulture),
        byte[] b => "b:" + Convert.ToBase64String(b),
        Guid g => "g:" + g.ToString("D"),
        _ => v.GetType().Name + ":" + Convert.ToString(v, CultureInfo.InvariantCulture),
    };

    static IEnumerable<string> Compare(TestCase tc, Outcome a, Outcome b)
    {
        if (a.Error != b.Error)
        {
            string Num(string? e) => e == null ? "none" : e.Split('|')[0];
            yield return a.Error != null && b.Error != null && Num(a.Error) == Num(b.Error)
                ? $"same error number {Num(a.Error)}, different message"
                : $"error: old {Num(a.Error)}, new {Num(b.Error)}";
            yield break;
        }
        if (tc.CompareRowsAffected && a.RecordsAffected != b.RecordsAffected) yield return $"rows affected: old {a.RecordsAffected}, new {b.RecordsAffected}";
        foreach (var d in CompareSets("result", tc, a.Sets, b.Sets)) yield return d;
        foreach (var d in CompareSets("rows written", tc, a.Snapshot, b.Snapshot)) yield return d;
    }

    static IEnumerable<string> CompareSets(string label, TestCase tc, List<ResultSet> a, List<ResultSet> b)
    {
        if (a.Count != b.Count) { yield return $"{label}: old has {a.Count} result set(s), new {b.Count}"; yield break; }
        for (int s = 0; s < a.Count; s++)
        {
            string where = $"{label} set {s + 1}";
            var x = a[s]; var y = b[s];
            if (!x.Columns.SequenceEqual(y.Columns))
            {
                int c = Enumerable.Range(0, Math.Min(x.Columns.Count, y.Columns.Count)).FirstOrDefault(i => x.Columns[i] != y.Columns[i], -1);
                yield return c >= 0 ? $"{where}: column {c + 1} is '{x.Columns[c]}' in old, '{y.Columns[c]}' in new"
                                    : $"{where}: old has {x.Columns.Count} columns, new {y.Columns.Count}";
                continue;
            }
            if (x.Rows.Count != y.Rows.Count) { yield return $"{where}: old has {x.Rows.Count} rows, new {y.Rows.Count}"; continue; }
            var (rx, ry) = (Arrange(tc, x), Arrange(tc, y));
            for (int r = 0; r < rx.Count; r++)
            {
                int c = Enumerable.Range(0, x.Columns.Count).FirstOrDefault(i => rx[r][i] != ry[r][i], -1);
                if (c >= 0) { yield return $"{where}: row {r + 1} differs in column '{x.Columns[c].Split(' ')[0]}'"; break; }
            }
        }
    }

    // Ordered: keep the order, but rows tied on the order keys may come in any order, so they are sorted within their tie.
    // Unordered: sort everything.
    static List<string[]> Arrange(TestCase tc, ResultSet rs)
    {
        static string Key(string[] row) => string.Join("\u0001", row);
        if (!tc.Ordered) return rs.Rows.OrderBy(Key, StringComparer.Ordinal).ToList();
        if (tc.OrderKeys.Count == 0) return rs.Rows;
        var keyIdx = tc.OrderKeys.Select(k => rs.Columns.FindIndex(c => c.Split(' ')[0].Equals(k, StringComparison.OrdinalIgnoreCase))).ToArray();
        // A result set without any of the keys (such as a count before the page) is compared in its order as it is.
        if (keyIdx.All(i => i < 0)) return rs.Rows;
        if (keyIdx.Any(i => i < 0)) throw new InvalidOperationException($"Case '{tc.Name}': an order key is not a column of the result.");
        var outRows = new List<string[]>();
        int start = 0;
        while (start < rs.Rows.Count)
        {
            int end = start + 1;
            while (end < rs.Rows.Count && keyIdx.All(i => rs.Rows[end][i] == rs.Rows[start][i])) end++;
            outRows.AddRange(rs.Rows.Skip(start).Take(end - start).OrderBy(Key, StringComparer.Ordinal));
            start = end;
        }
        return outRows;
    }

    static async Task<string> StateHash(SqlConnection conn, TestCase tc, Dictionary<string, object?> set)
    {
        await using var cmd = Command(conn, null, tc, set, tc.Snapshot, null);
        await using var r = await cmd.ExecuteReaderAsync();
        var sb = new StringBuilder();
        do { var rs = await Read(r, new HashSet<string>()); foreach (var row in rs.Rows) sb.Append(string.Join("\u0001", row)).Append('\u0002'); }
        while (await r.NextResultAsync());
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    static async Task<List<Dictionary<string, object?>>> ReadParamSets(SqlConnection conn, string sql, int max)
    {
        var list = new List<Dictionary<string, object?>>();
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 180 };
        await using var r = await cmd.ExecuteReaderAsync();
        while (list.Count < max && await r.ReadAsync())
        {
            var d = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (int c = 0; c < r.FieldCount; c++) d["@" + r.GetName(c).TrimStart('@')] = r.IsDBNull(c) ? null : r.GetValue(c);
            list.Add(d);
        }
        return list;
    }

    static async Task<bool> ProcExists(SqlConnection conn, string name)
    {
        await using var cmd = new SqlCommand(name.StartsWith('#')
            ? "SELECT CASE WHEN OBJECT_ID(N'tempdb..' + @n) IS NULL THEN 0 ELSE 1 END"
            : "SELECT CASE WHEN OBJECT_ID(@n, N'P') IS NULL THEN 0 ELSE 1 END", conn);
        cmd.Parameters.Add(new SqlParameter("@n", SqlDbType.NVarChar, 300) { Value = name });
        return Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
    }

    static async Task Exec(SqlConnection conn, SqlTransaction? tx, string sql)
    {
        await using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = 180 };
        await cmd.ExecuteNonQueryAsync();
    }
}
