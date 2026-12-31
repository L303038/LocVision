using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Encodings.Web;

namespace ZhongHao.Vision.Services;

// Windows 10/11 inbox SQLite. One row per workpiece, the latest accepted reading per
// station. A transaction changes both the workpiece and the corresponding counters.
internal sealed class ProductionStore : IDisposable
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        IncludeFields = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private const string Library = "winsqlite3.dll";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string file, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close_v2(IntPtr db);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_errmsg(IntPtr db);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int count, out IntPtr stmt, IntPtr tail);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_bind_text(IntPtr stmt, int i, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, int n, IntPtr cleanup);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_column_text(IntPtr stmt, int i);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(IntPtr stmt);

    private IntPtr _db;
    public string FileName { get; }

    public ProductionStore(string path, bool readOnly = false)
    {
        FileName = path;
        try
        {
            if (!readOnly) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Check(sqlite3_open_v2(path, out _db, readOnly ? 1 : 6, IntPtr.Zero));
            Check(sqlite3_busy_timeout(_db, 1500));
            if (readOnly)
            {
                if (!Query("SELECT 1 FROM sqlite_master WHERE type='table' AND name='part_cards'").Any())
                    throw new InvalidDataException("记录库缺少工件摘要表，请检查所选文件。");
                return;
            }
            Do("PRAGMA journal_mode=WAL");
            Do("PRAGMA synchronous=NORMAL");
            Do("CREATE TABLE IF NOT EXISTS parts(seq INTEGER PRIMARY KEY AUTOINCREMENT, batch TEXT NOT NULL, item TEXT NOT NULL, status TEXT NOT NULL, body TEXT NOT NULL, UNIQUE(batch,item))");
            Do("CREATE INDEX IF NOT EXISTS batch_recent ON parts(batch,seq)");
            Do("CREATE INDEX IF NOT EXISTS pending ON parts(status,batch)");
            Do("CREATE TABLE IF NOT EXISTS totals(batch TEXT PRIMARY KEY, body TEXT NOT NULL, touched INTEGER NOT NULL)");
            // 工件详情和列表摘要在同一事务内写入，共用本次记录的序号。
            Do("CREATE TABLE IF NOT EXISTS part_cards(revision INTEGER PRIMARY KEY, batch TEXT NOT NULL, item TEXT NOT NULL, has_ng INTEGER NOT NULL, card TEXT NOT NULL, UNIQUE(batch,item))");
        }
        catch { Dispose(); throw; }
    }

    private void Check(int rc)
    {
        if (rc != 0) throw new IOException("批次记录写入或读取失败 · " +
            (_db == IntPtr.Zero ? $"SQLite {rc}" : Marshal.PtrToStringUTF8(sqlite3_errmsg(_db))));
    }

    private static string Column(IntPtr stmt, int index) =>
        Marshal.PtrToStringUTF8(sqlite3_column_text(stmt, index)) ?? "";

    private IEnumerable<string> Query(string sql, params string[] args) =>
        ReadRows(sql, args, stmt => Column(stmt, 0));

    private IEnumerable<T> ReadRows<T>(string sql, string[] args, Func<IntPtr, T> read)
    {
        ObjectDisposedException.ThrowIf(_db == IntPtr.Zero, this);
        Check(sqlite3_prepare_v2(_db, sql, -1, out var stmt, IntPtr.Zero));
        try
        {
            for (int i = 0; i < args.Length; i++) Check(sqlite3_bind_text(stmt, i + 1, args[i], -1, new IntPtr(-1)));
            int rc;
            while ((rc = sqlite3_step(stmt)) == 100) yield return read(stmt);
            if (rc != 101) Check(rc);
        }
        finally { sqlite3_finalize(stmt); }
    }

    private void Do(string sql, params string[] args) { foreach (var _ in Query(sql, args)) { } }

    internal void Atomic(Action job, bool writing = true)
    {
        Do(writing ? "BEGIN IMMEDIATE" : "BEGIN");
        try { job(); Do("COMMIT"); }
        catch { try { Do("ROLLBACK"); } catch (IOException) { } throw; }
    }

    private static DashboardSession.Part Parse(string text) =>
        JsonSerializer.Deserialize<DashboardSession.Part>(text, Json) ?? throw new InvalidDataException("批次记录为空。");

    internal DashboardSession.Part? Get(string batch, string part) =>
        Query("SELECT body FROM parts WHERE batch=? AND item=?", batch, part).Select(Parse).FirstOrDefault();
    internal sealed record ReviewRow(string Id, string Verdict, string Slot, int Recorded, string Time, string[] Ng, string[] Untested)
    {
        [System.Text.Json.Serialization.JsonIgnore] internal string Revision { get; init; } = "";
        internal static ReviewRow From(DashboardSession.Part part) => new(part.Id, part.Verdict, part.Slot,
            part.Stations.Values.Count(s => s.Get("code") != "MISSING"), part.Time,
            part.Stations.Values.Where(s => s.Result == "NG").Select(s => s.Name).ToArray(),
            part.Stations.Values.Where(s => s.Result is not ("OK" or "NG")).Select(s => s.Name).ToArray());
    }

    internal DashboardSession.Part? Review(string batch, ReviewRow row) =>
        Query("SELECT body FROM parts WHERE batch=? AND item=? AND seq=?", batch, row.Id, row.Revision)
            .Select(Parse).FirstOrDefault();

    internal string? ExistingPart(string batch, IEnumerable<string> ids)
    {
        // Check the whole selection before starting, without reading/deserializing part bodies.
        foreach (var chunk in ids.Chunk(200))
        {
            var slots = string.Join(",", Enumerable.Repeat("?", chunk.Length));
            var match = Query($"SELECT item FROM parts WHERE batch=? AND item IN ({slots}) LIMIT 1", [batch, .. chunk]).FirstOrDefault();
            if (match != null) return match;
        }
        return null;
    }

    internal IEnumerable<DashboardSession.Part> List(string batch, int limit = -1, int skip = 0) =>
        Query("SELECT body FROM parts WHERE batch=? ORDER BY seq DESC LIMIT ? OFFSET ?", batch, limit.ToString(), skip.ToString()).Select(Parse);
    internal (ReviewRow[] Parts, long Count, int Page) Search(string batch, string? status, string fragment, int page, int size,
        Dictionary<string, ReviewRow>? pageCache = null, bool exact = false, string? locate = null, bool stationNg = false)
    {
        var args = new List<string> { batch };
        string where = " FROM parts WHERE batch=?";
        if (status != null) { where += " AND status=?"; args.Add(status); }
        if (stationNg)
            where += " AND EXISTS (SELECT 1 FROM part_cards WHERE revision=parts.seq AND has_ng=1)";
        if (fragment.Length > 0)
        {
            where += exact ? " AND item=?" : " AND instr(lower(item),lower(?))>0";
            args.Add(fragment);
        }
        long total = !stationNg && status == null && fragment == "" ? Summary(batch).All.Total :
            long.Parse(Query("SELECT COUNT(*)" + where, args.ToArray()).Single(), System.Globalization.CultureInfo.InvariantCulture);
        // Follow a selected part across a page boundary as the live list grows,
        // respecting the active search and station filters.
        if (locate is { Length: > 0 } && total > size)
        {
            string rankSql = "SELECT COUNT(*)" + where + " AND seq > (SELECT seq FROM parts WHERE batch=? AND item=?)";
            long rank = long.Parse(Query(rankSql, [.. args, batch, locate]).Single(), System.Globalization.CultureInfo.InvariantCulture);
            page = (int)Math.Min(int.MaxValue, rank / size);
        }
        int active = (int)Math.Clamp(page, 0L, Math.Max(0, (total - 1) / size));
        args.Add(size.ToString());
        args.Add(((long)active * size).ToString());
        // INSERT OR REPLACE assigns a new AUTOINCREMENT seq for every change, including
        // a reinspection under the same part ID. Reuse only unchanged rows of this dialog.
        var visible = pageCache == null ? null : new HashSet<string>(StringComparer.Ordinal);
        const string card = "(SELECT card FROM part_cards WHERE revision=parts.seq)";
        var items = ReadRows("SELECT seq," + card + where + " ORDER BY seq DESC LIMIT ? OFFSET ?", args.ToArray(), stmt =>
        {
            string seq = Column(stmt, 0);
            visible?.Add(seq);
            if (pageCache != null && pageCache.TryGetValue(seq, out var found)) return found;
            string compact = Column(stmt, 1);
            if (compact.Length == 0) throw new InvalidDataException($"工件记录 {seq} 缺少摘要。");
            var row = JsonSerializer.Deserialize<ReviewRow>(compact, Json) ?? throw new InvalidDataException("工件摘要为空。");
            row = row with { Revision = seq };
            if (pageCache != null) pageCache.Add(seq, row);
            return row;
        }).ToArray();
        if (pageCache != null && pageCache.Count > items.Length)
            foreach (var key in pageCache.Keys.Where(k => !visible!.Contains(k)).ToArray()) pageCache.Remove(key);
        return (items, total, active);
    }

    internal DashboardSession.Part[] InFlight() => Query("SELECT body FROM parts WHERE status=''").Select(Parse).ToArray();
    internal string[] Batches() => Query("SELECT batch FROM totals ORDER BY touched DESC").ToArray();
    // The first read pins a WAL snapshot, BEGIN alone is deferred. Keep the
    // dedicated reader open across both spreadsheet passes. Closing it releases
    // the read transaction, including on cancellation or an I/O failure.
    internal static ProductionStore OpenSnapshot(string file, string batch, out DashboardTotals totals)
    {
        var reader = new ProductionStore(file, readOnly: true);
        try
        {
            reader.Do("BEGIN");
            totals = reader.Summary(batch);
            return reader;
        }
        catch { reader.Dispose(); throw; }
    }

    internal DashboardTotals Summary(string batch) =>
        Query("SELECT body FROM totals WHERE batch=?", batch).Select(t => JsonSerializer.Deserialize<DashboardTotals>(t, Json)).FirstOrDefault() ?? new();

    internal void Set(DashboardSession.Part part, DashboardTotals totals)
    {
        Do("INSERT OR REPLACE INTO parts(batch,item,status,body) VALUES(?,?,?,?)",
            part.Batch, part.Id, part.Verdict, JsonSerializer.Serialize(part, Json));
        var card = ReviewRow.From(part);
        Do("INSERT OR REPLACE INTO part_cards(revision,batch,item,has_ng,card) VALUES(last_insert_rowid(),?,?,?,?)",
            part.Batch, part.Id, card.Ng.Length > 0 ? "1" : "0", JsonSerializer.Serialize(card, Json));
        Do("INSERT OR REPLACE INTO totals(batch,body,touched) VALUES(?,?,?)",
            part.Batch, JsonSerializer.Serialize(totals, Json), part.Order.ToString());
    }

    internal void Remove(string batch) => Atomic(() =>
    {
        Do("DELETE FROM parts WHERE batch=?", batch);
        Do("DELETE FROM part_cards WHERE batch=?", batch);
        // Retain the batch identifier and its original recency, even after a restart.
        // Clearing a historical batch must not bring it to the front.
        Do("UPDATE totals SET body=? WHERE batch=?", JsonSerializer.Serialize(new DashboardTotals(), Json), batch);
    });

    public void Dispose()
    {
        if (_db != IntPtr.Zero) sqlite3_close_v2(_db);
        _db = IntPtr.Zero;
        GC.SuppressFinalize(this);
    }
    ~ProductionStore() { Dispose(); }
}
