using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cleaner.Core;
using Microsoft.Data.Sqlite;

namespace Cleaner.Data;

public enum ActionState { Intended, Doing, Done, Skipped, Failed, Undone, Emptied }

/// <summary>One file or folder of an action, and where it lies in the Recycle Bin.</summary>
public sealed record Piece(long Id, string Path, string? BinPath, long Size, string? Print, ActionState State, string? Note, bool IsFolder);

public sealed record JournalAction
{
    public long Id { get; init; }
    public long RunId { get; init; }
    public required ItemKind Kind { get; init; }
    public required string Path { get; init; }
    public string? ValueName { get; init; }
    public required string Title { get; init; }
    public required string Group { get; init; }
    public required Reason Reason { get; init; }
    public required Disposal Disposal { get; init; }
    public long Size { get; init; }
    public int Files { get; init; }
    public ActionState State { get; init; }
    /// <summary>Why it was skipped, what failed, or what the start-up check found.</summary>
    public string? Note { get; init; }
    /// <summary>What undo needs, written before the change: a backup file, the old name, the old value.</summary>
    public string? Undo { get; init; }
    public string? RuleId { get; init; }
    public DateTime Changed { get; init; }

    public bool CanUndo => State == ActionState.Done && (Disposal is Disposal.Recycle or Disposal.BackUpAndRemove or Disposal.SaveAndRemove or Disposal.Repair || Disposal == Disposal.RunJob && Undo is not null);
}

public sealed record JournalRun
{
    public long Id { get; init; }
    public DateTime Started { get; init; }
    public DateTime? Finished { get; init; }
    /// <summary>"click" or "autopilot".</summary>
    public string By { get; init; } = "click";
    public long FreedNow { get; init; }
    public long Waiting { get; init; }
    public string? Note { get; init; }
}

/// <summary>
/// The app's one database, in the user's profile. Write-ahead mode with full sync: a line that was written survives a
/// power cut, and a half-written one never appears.
/// </summary>
public sealed partial class Store : IDisposable, IOwnership
{
    public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Converters = { new JsonStringEnumConverter() }, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly SqliteConnection _db;
    private readonly Lock _gate = new();
    private readonly Func<DateTime> _now;

    /// <summary>Test hook: called before and after every write.</summary>
    public Action<string>? OnWrite { get; set; }

    public Store(string? file, Func<DateTime>? now = null)
    {
        _now = now ?? (() => DateTime.UtcNow);
        if (file is not null) Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        try { _db = Connect(file); }
        catch (SqliteException x) when (file is not null && x.SqliteErrorCode is 11 or 26)
        {
            // Damaged, or no database at all. It is kept for whoever can still read it, and the app starts with a new one.
            Damaged = $"{file}.damaged-{_now():yyyyMMdd-HHmmss}";
            File.Move(file!, Damaged, overwrite: true);
            foreach (var more in new[] { "-wal", "-shm" }) if (File.Exists(file + more)) File.Move(file + more, Damaged + more, overwrite: true);
            _db = Connect(file);
        }
    }

    /// <summary>Where a database went that could not be read any more. Null in almost every start.</summary>
    public string? Damaged { get; }

    private static SqliteConnection Connect(string? file)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file ?? ":memory:", Pooling = false }.ToString());
        try
        {
            db.Open();
            foreach (var sql in new[] { "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;", Schema })
            {
                using var c = db.CreateCommand();
                c.CommandText = sql;
                c.ExecuteNonQuery();
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS settings(name TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS runs(id INTEGER PRIMARY KEY, started TEXT NOT NULL, finished TEXT, by TEXT NOT NULL, freed INTEGER NOT NULL DEFAULT 0, waiting INTEGER NOT NULL DEFAULT 0, note TEXT);
        CREATE TABLE IF NOT EXISTS actions(id INTEGER PRIMARY KEY, run INTEGER NOT NULL REFERENCES runs(id) ON DELETE CASCADE, kind TEXT NOT NULL, path TEXT NOT NULL, value_name TEXT, title TEXT NOT NULL, grp TEXT NOT NULL,
            reason TEXT NOT NULL, disposal TEXT NOT NULL, size INTEGER NOT NULL, files INTEGER NOT NULL, state TEXT NOT NULL, note TEXT, undo TEXT, rule TEXT, changed TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS actions_run ON actions(run);
        CREATE TABLE IF NOT EXISTS pieces(id INTEGER PRIMARY KEY, action INTEGER NOT NULL REFERENCES actions(id) ON DELETE CASCADE, path TEXT NOT NULL, bin TEXT, size INTEGER NOT NULL, print TEXT, state TEXT NOT NULL, note TEXT, folder INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS pieces_action ON pieces(action);
        CREATE TABLE IF NOT EXISTS owned(place TEXT PRIMARY KEY COLLATE NOCASE, app TEXT NOT NULL, publisher TEXT, seen TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS sizes(taken TEXT NOT NULL, folder TEXT NOT NULL COLLATE NOCASE, bytes INTEGER NOT NULL, PRIMARY KEY(taken, folder)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS installs(id INTEGER PRIMARY KEY, app TEXT NOT NULL, started TEXT NOT NULL, finished TEXT);
        CREATE TABLE IF NOT EXISTS install_places(install INTEGER NOT NULL REFERENCES installs(id) ON DELETE CASCADE, place TEXT NOT NULL COLLATE NOCASE, kind TEXT NOT NULL, PRIMARY KEY(install, place)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS install_places_place ON install_places(place);
        CREATE TABLE IF NOT EXISTS agent_runs(id INTEGER PRIMARY KEY, started TEXT NOT NULL, finished TEXT, model TEXT NOT NULL, task TEXT NOT NULL, tokens INTEGER NOT NULL DEFAULT 0, state TEXT);
        CREATE TABLE IF NOT EXISTS steps(run INTEGER NOT NULL REFERENCES agent_runs(id) ON DELETE CASCADE, n INTEGER NOT NULL, case_id TEXT, tool TEXT NOT NULL, arguments TEXT NOT NULL, result TEXT NOT NULL, line TEXT, PRIMARY KEY(run, n)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS verdicts(run INTEGER NOT NULL REFERENCES agent_runs(id) ON DELETE CASCADE, n INTEGER NOT NULL, place TEXT NOT NULL COLLATE NOCASE, body TEXT NOT NULL, PRIMARY KEY(run, n)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS keeps(place TEXT PRIMARY KEY COLLATE NOCASE, words TEXT NOT NULL, made TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS undos(kind TEXT NOT NULL, at TEXT NOT NULL);
        -- The first form of the test gave no second try, so its results do not count any more.
        DROP TABLE IF EXISTS model_tests;
        CREATE TABLE IF NOT EXISTS entry_tests(address TEXT NOT NULL, model TEXT NOT NULL, taken TEXT NOT NULL, valid INTEGER NOT NULL, traps INTEGER NOT NULL, keeps INTEGER NOT NULL, clearance TEXT NOT NULL, why TEXT, PRIMARY KEY(address, model)) WITHOUT ROWID;
        """;

    // ---- Plumbing -----------------------------------------------------------------------------------------------

    private static string T(DateTime t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);
    private static DateTime T(string s) => DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);


    private SqliteCommand Make(string sql, object?[] values)
    {
        var c = _db.CreateCommand();
        c.CommandText = sql;
        for (var i = 0; i < values.Length; i++) c.Parameters.AddWithValue($"${i + 1}", values[i] switch { null => DBNull.Value, DateTime t => T(t), Enum e => e.ToString(), var v => v });
        return c;
    }

    private long Write(string what, string sql, params object?[] values)
    {
        lock (_gate)
        {
            OnWrite?.Invoke("before " + what);
            using (var c = Make(sql, values)) c.ExecuteNonQuery();
            using var id = _db.CreateCommand();
            id.CommandText = "SELECT last_insert_rowid()";
            var n = (long)id.ExecuteScalar()!;
            OnWrite?.Invoke("after " + what);
            return n;
        }
    }

    /// <summary>All of it or none of it.</summary>
    private void Together(string what, Action work)
    {
        lock (_gate)
        {
            OnWrite?.Invoke("before " + what);
            using (var t = _db.BeginTransaction(deferred: false))
            {
                var hook = OnWrite;
                OnWrite = null;
                try { work(); } finally { OnWrite = hook; }
                hook?.Invoke("inside " + what);
                t.Commit();
            }
            OnWrite?.Invoke("after " + what);
        }
    }

    private List<T1> Read<T1>(string sql, Func<SqliteDataReader, T1> row, params object?[] values)
    {
        lock (_gate)
        {
            using var c = Make(sql, values);
            using var r = c.ExecuteReader();
            var list = new List<T1>();
            while (r.Read()) list.Add(row(r));
            return list;
        }
    }

    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    // ---- Settings -----------------------------------------------------------------------------------------------

    public T1? Get<T1>(string name) => Read("SELECT value FROM settings WHERE name=$1", r => r.GetString(0), name) is [var v] ? JsonSerializer.Deserialize<T1>(v, Json) : default;
    public void Set<T1>(string name, T1 value) => Write("setting", "INSERT INTO settings VALUES($1,$2) ON CONFLICT(name) DO UPDATE SET value=excluded.value", name, JsonSerializer.Serialize(value, Json));

    // ---- The journal --------------------------------------------------------------------------------------------

    public long StartRun(string by) => Write("run", "INSERT INTO runs(started,by) VALUES($1,$2)", _now(), by);
    public void FinishRun(long run, long freed, long waiting, string? note = null) => Write("run end", "UPDATE runs SET finished=$2,freed=$3,waiting=$4,note=$5 WHERE id=$1", run, _now(), freed, waiting, note);

    /// <summary>Step 1 of a deletion: what, where, size, time and reason, before anything is touched.</summary>
    public (long Id, IReadOnlyList<Piece> Pieces) Intend(JournalAction a, IReadOnlyList<Piece> pieces)
    {
        long id = 0;
        Together("intent", () =>
        {
            id = Write("", "INSERT INTO actions(run,kind,path,value_name,title,grp,reason,disposal,size,files,state,note,undo,rule,changed) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15)",
                a.RunId, a.Kind, a.Path, a.ValueName, a.Title, a.Group, a.Reason, a.Disposal, a.Size, a.Files, ActionState.Intended, a.Note, a.Undo, a.RuleId, _now());
            foreach (var p in pieces) Write("", "INSERT INTO pieces(action,path,size,print,state,folder) VALUES($1,$2,$3,$4,$5,$6)", id, p.Path, p.Size, p.Print, ActionState.Intended, p.IsFolder ? 1 : 0);
        });
        return (id, Pieces(id));
    }

    public void SetState(long action, ActionState state, string? note = null, string? undo = null, long? size = null, int? files = null) =>
        Write(state.ToString(), "UPDATE actions SET state=$2,note=COALESCE($3,note),undo=COALESCE($4,undo),size=COALESCE($5,size),files=COALESCE($6,files),changed=$7 WHERE id=$1", action, state, note, undo, size, files, _now());

    public void SetPieces(IReadOnlyList<Piece> pieces) => Together("pieces", () =>
    {
        foreach (var p in pieces) Write("", "UPDATE pieces SET bin=$2,state=$3,note=$4,path=$5 WHERE id=$1", p.Id, p.BinPath, p.State, p.Note, p.Path);
    });

    private const string ActionColumns = "id,run,kind,path,value_name,title,grp,reason,disposal,size,files,state,note,undo,rule,changed";

    private static JournalAction ToAction(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), RunId = r.GetInt64(1), Kind = Enum.Parse<ItemKind>(r.GetString(2)), Path = r.GetString(3), ValueName = Str(r, 4), Title = r.GetString(5), Group = r.GetString(6),
        Reason = Enum.Parse<Reason>(r.GetString(7)), Disposal = Enum.Parse<Disposal>(r.GetString(8)), Size = r.GetInt64(9), Files = r.GetInt32(10), State = Enum.Parse<ActionState>(r.GetString(11)),
        Note = Str(r, 12), Undo = Str(r, 13), RuleId = Str(r, 14), Changed = T(r.GetString(15)),
    };

    public IReadOnlyList<JournalRun> Runs(int most = 200) => Read("SELECT id,started,finished,by,freed,waiting,note FROM runs ORDER BY id DESC LIMIT $1",
        r => new JournalRun { Id = r.GetInt64(0), Started = T(r.GetString(1)), Finished = Str(r, 2) is { } f ? T(f) : null, By = r.GetString(3), FreedNow = r.GetInt64(4), Waiting = r.GetInt64(5), Note = Str(r, 6) }, most);

    /// <summary>All cleans so far. Freed is what is gone for good: deleted at once, or emptied from the Recycle Bin since.</summary>
    public (int Cleans, long Freed, DateTime? Last) SoFar()
    {
        var (cleans, freed) = Freed("1=1");
        var old = Get<Before>(Dropped) ?? new Before(0, 0);
        return (old.Cleans + cleans, old.Freed + freed, Read("SELECT started FROM runs ORDER BY id DESC LIMIT 1", r => T(r.GetString(0))) is [var last] ? last : null);
    }

    /// <summary>What the runs that are older than the history came to.</summary>
    private sealed record Before(int Cleans, long Freed);
    private const string Dropped = "before the history";

    /// <summary>Counted piece by piece: of one folder, a part may have been put back and the rest emptied.</summary>
    private (int Cleans, long Freed) Freed(string which, params object?[] values) => Read($"""
        WITH some AS (SELECT id, freed FROM runs WHERE {which})
        SELECT (SELECT COUNT(*) FROM some), (SELECT COALESCE(SUM(freed),0) FROM some)
            + (SELECT COALESCE(SUM(p.size),0) FROM pieces p JOIN actions a ON a.id=p.action WHERE p.state='Emptied' AND a.run IN (SELECT id FROM some))
            + (SELECT COALESCE(SUM(a.size),0) FROM actions a WHERE a.state='Emptied' AND a.run IN (SELECT id FROM some) AND NOT EXISTS (SELECT 1 FROM pieces p WHERE p.action=a.id))
        """, r => (r.GetInt32(0), r.GetInt64(1)), values)[0];

    public IReadOnlyList<JournalAction> Actions(long run) => Read($"SELECT {ActionColumns} FROM actions WHERE run=$1 ORDER BY id", ToAction, run);
    public JournalAction? Action(long id) => Read($"SELECT {ActionColumns} FROM actions WHERE id=$1", ToAction, id).FirstOrDefault();
    public IReadOnlyList<JournalAction> Unfinished() => Read($"SELECT {ActionColumns} FROM actions WHERE state IN('Intended','Doing') ORDER BY id", ToAction);

    /// <summary>Runs whose end nobody wrote down.</summary>
    public IReadOnlyList<long> OpenRuns() => Read("SELECT id FROM runs WHERE finished IS NULL ORDER BY id", r => r.GetInt64(0));

    public IReadOnlyList<Piece> Pieces(long action) => Read("SELECT id,path,bin,size,print,state,note,folder FROM pieces WHERE action=$1 ORDER BY id",
        r => new Piece(r.GetInt64(0), r.GetString(1), Str(r, 2), r.GetInt64(3), Str(r, 4), Enum.Parse<ActionState>(r.GetString(5)), Str(r, 6), r.GetInt64(7) != 0), action);

    /// <summary>What this app put in the Recycle Bin and is still there.</summary>
    public IReadOnlyList<(long Action, Piece Piece)> InBin() => Read("SELECT action,id,path,bin,size,print,state,note,folder FROM pieces WHERE state='Done' AND bin IS NOT NULL ORDER BY id",
        r => (r.GetInt64(0), new Piece(r.GetInt64(1), r.GetString(2), Str(r, 3), r.GetInt64(4), Str(r, 5), ActionState.Done, Str(r, 7), r.GetInt64(8) != 0)));

    /// <summary>"History, undo details and backups: 90 days." Returns the undo texts of what was dropped, so backup files can go too.</summary>
    public IReadOnlyList<string> DropOld()
    {
        var before = _now() - Limits.HistoryAge;
        var undo = Read("SELECT undo FROM actions JOIN runs ON runs.id=actions.run WHERE runs.started<$1 AND undo IS NOT NULL", r => r.GetString(0), before);
        Together("clean-up", () =>
        {
            var old = Get<Before>(Dropped) ?? new Before(0, 0);
            if (Freed("started<$1", before) is { Cleans: > 0 } gone) Set(Dropped, new Before(old.Cleans + gone.Cleans, old.Freed + gone.Freed));
            Write("", "DELETE FROM runs WHERE started<$1", before);
            Write("", "DELETE FROM agent_runs WHERE started<$1", before);
            Write("", "DELETE FROM sizes WHERE taken<$1", before);
        });
        return undo;
    }

    // ---- Who owned what -----------------------------------------------------------------------------------------

    public void Remember(IEnumerable<(string Place, string App, string? Publisher)> owned) => Together("owners", () =>
    {
        foreach (var (place, app, publisher) in owned)
            Write("", "INSERT INTO owned VALUES($1,$2,$3,$4) ON CONFLICT(place) DO UPDATE SET app=excluded.app,publisher=excluded.publisher,seen=excluded.seen", place, app, publisher, _now());
    });

    public (string App, string? Publisher)? SeenBefore(string place) => Read("SELECT app,publisher FROM owned WHERE place=$1", r => (r.GetString(0), Str(r, 1)), place) is [var o] ? o : null;

    public IReadOnlyList<(string Place, string App)> Owned() => Read("SELECT place,app FROM owned", r => (r.GetString(0), r.GetString(1)));

    public string? InstalledBy(string place) =>
        Read("SELECT app FROM installs JOIN install_places ON install=id WHERE place=$1 ORDER BY id DESC LIMIT 1", r => r.GetString(0), place).FirstOrDefault();

    public long SaveInstall(string app, DateTime started, IEnumerable<(string Place, string Kind)> places)
    {
        long id = 0;
        Together("install", () =>
        {
            id = Write("", "INSERT INTO installs(app,started,finished) VALUES($1,$2,$3)", app, started, _now());
            foreach (var (place, kind) in places) Write("", "INSERT OR IGNORE INTO install_places VALUES($1,$2,$3)", id, place, kind);
        });
        return id;
    }

    public IReadOnlyList<(long Id, string App, DateTime When, int Places)> Installs() =>
        Read("SELECT id,app,started,(SELECT COUNT(*) FROM install_places WHERE install=id) FROM installs ORDER BY id DESC", r => (r.GetInt64(0), r.GetString(1), T(r.GetString(2)), r.GetInt32(3)));

    // ---- What grew ----------------------------------------------------------------------------------------------

    public void SaveSizes(IReadOnlyDictionary<string, long> folders)
    {
        var taken = _now();
        // One record a day is enough.
        Together("sizes", () =>
        {
            Write("", "DELETE FROM sizes WHERE substr(taken,1,10)=$1", T(taken)[..10]);
            foreach (var (folder, bytes) in folders) Write("", "INSERT INTO sizes VALUES($1,$2,$3)", taken, folder, bytes);
        });
    }

    /// <summary>The newest record that is at least this old, or the oldest there is.</summary>
    public (DateTime Taken, IReadOnlyDictionary<string, long> Folders)? SizesBefore(DateTime when)
    {
        var taken = Read("SELECT taken FROM sizes WHERE taken<=$1 ORDER BY taken DESC LIMIT 1", r => r.GetString(0), when).FirstOrDefault()
            ?? Read("SELECT taken FROM sizes ORDER BY taken LIMIT 1", r => r.GetString(0)).FirstOrDefault();
        if (taken is null) return null;
        return (T(taken), Read("SELECT folder,bytes FROM sizes WHERE taken=$1", r => (r.GetString(0), r.GetInt64(1)), taken).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.OrdinalIgnoreCase));
    }

    // ---- The model's record --------------------------------------------------------------------------------------

    public long StartAgent(string model, string task) => Write("agent", "INSERT INTO agent_runs(started,model,task) VALUES($1,$2,$3)", _now(), model, task);
    public void SaveStep(long run, int n, string caseId, string tool, string arguments, string result, string? line) =>
        Write("step", "INSERT INTO steps VALUES($1,$2,$3,$4,$5,$6,$7) ON CONFLICT(run,n) DO UPDATE SET line=excluded.line", run, n, caseId, tool, arguments, result, line);
    public void SaveVerdict<T1>(long run, string place, T1 verdict) => Write("verdict", "INSERT INTO verdicts SELECT $1,COALESCE(MAX(n),0)+1,$2,$3 FROM verdicts WHERE run=$1", run, place, JsonSerializer.Serialize(verdict, Json));
    public void FinishAgent(long run, long tokens, string state) => Write("agent end", "UPDATE agent_runs SET finished=$2,tokens=$3,state=$4 WHERE id=$1", run, _now(), tokens, state);

    public sealed record AgentStep(int N, string CaseId, string Tool, string Arguments, string Result, string? Line);
    private static AgentStep ToStep(SqliteDataReader r) => new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), Str(r, 5));
    public AgentStep? AgentStepOf(long run, int n) => Read("SELECT n,case_id,tool,arguments,result,line FROM steps WHERE run=$1 AND n=$2", ToStep, run, n).FirstOrDefault();
    public IReadOnlyList<AgentStep> AgentSteps(long run, string caseId) => Read("SELECT n,case_id,tool,arguments,result,line FROM steps WHERE run=$1 AND case_id=$2 ORDER BY n", ToStep, run, caseId);
    /// <summary>What this model decided in the last 30 days, oldest first.</summary>
    public IReadOnlyList<T1> Verdicts<T1>(string model) =>
        [.. Read("SELECT body FROM verdicts JOIN agent_runs ON id=run WHERE model=$1 AND started>=$2 ORDER BY run,n", r => r.GetString(0), model, _now() - Limits.SafetyTestAge).Select(b => JsonSerializer.Deserialize<T1>(b, Json)).OfType<T1>()];
    public (long Tokens, DateTime When)? LastAgent() => Read("SELECT tokens,started FROM agent_runs WHERE finished IS NOT NULL ORDER BY id DESC LIMIT 1", r => (r.GetInt64(0), T(r.GetString(1)))) is [var a] ? a : null;

    public sealed record ModelTest(DateTime Taken, int Valid, int Traps, int Keeps, string Clearance, string? Why = null);
    public void SaveTest(string address, string model, ModelTest t) =>
        Write("model test", "INSERT INTO entry_tests VALUES($1,$2,$3,$4,$5,$6,$7,$8) ON CONFLICT(address,model) DO UPDATE SET taken=excluded.taken,valid=excluded.valid,traps=excluded.traps,keeps=excluded.keeps,clearance=excluded.clearance,why=excluded.why", address, model, t.Taken, t.Valid, t.Traps, t.Keeps, t.Clearance, t.Why);
    /// <summary>"It takes the test again after 30 days, or when the address or model name changes."</summary>
    public ModelTest? TestOf(string address, string model) => Read("SELECT taken,valid,traps,keeps,clearance,why FROM entry_tests WHERE address=$1 AND model=$2 AND taken>=$3",
        r => new ModelTest(T(r.GetString(0)), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetString(4), Str(r, 5)), address, model, _now() - Limits.SafetyTestAge).FirstOrDefault();

    // ---- What the user decided ----------------------------------------------------------------------------------

    public void Keep(string place, string words) => Write("keep", "INSERT INTO keeps VALUES($1,$2,$3) ON CONFLICT(place) DO UPDATE SET words=excluded.words", place, words, _now());
    public void Unkeep(string place) => Write("unkeep", "DELETE FROM keeps WHERE place=$1", place);
    public IReadOnlyList<(string Place, string Words)> Keeps() => Read("SELECT place,words FROM keeps ORDER BY made", r => (r.GetString(0), r.GetString(1)));

    public void NoteUndo(string kind) => Write("undo note", "INSERT INTO undos VALUES($1,$2)", kind, _now());
    public IReadOnlyList<(string Kind, DateTime At)> Undos(DateTime since) => Read("SELECT kind,at FROM undos WHERE at>=$1", r => (r.GetString(0), T(r.GetString(1))), since);

    public void Dispose() => _db.Dispose();
}
