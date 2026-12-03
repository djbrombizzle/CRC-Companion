using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;

/// <summary>
/// .NET startup hook entry point (DOTNET_STARTUP_HOOKS): the runtime calls Initialize before CRC's Main. It only starts
/// background threads; CRC starts as usual.
/// </summary>
internal class StartupHook
{
    public static void Initialize()
    {
        try { CrcBridge.Bridge.Start(); }
        catch (Exception e) { CrcBridge.Bridge.Log("start failed: " + e); }
    }
}

namespace CrcBridge
{
    /// <summary>
    /// Copies the live data CRC receives (ERAM / STARS / ASDE-X / Tower Cab / ground targets and tracks) to ERAMv2.
    /// CRC's EntitySubscriptionManager publishes every entity received from vNAS (hub and UDP) on Rx subjects; the
    /// bridge adds one more subscriber to them and writes a JSON line per update to the named pipe
    /// "ERAMv2.CrcBridge". The one thing that goes the other way is a data block position ("4 AAL123", "/2 AAL123",
    /// "4/2 AAL123") ERAMv2 writes to the pipe "ERAMv2.CrcBridge.In": the bridge hands it to CRC's own ERAM
    /// InputManager.ExecuteCommand (the method CRC's own FDB menus use), as if typed into CRC's MCA, and CRC sends it to
    /// vNAS over its existing connection. Anything else on that pipe is refused.
    /// </summary>
    public static class Bridge
    {
        public const string PipeName = "ERAMv2.CrcBridge";
        // 2: pointouts ("po"). 3: ERAM track status ("ts": Coasting / Frozen), ERAM targets with no code ("nocode") and
        // CRC's Feedback Area ("fb"). 4: ERAM data block positions ("EramDataBlock": ldr, ll) and the command pipe
        // ("ERAMv2.CrcBridge.In": data block positions only).
        // 5: several readers at once (ERAMv2 and CRC Companion), each getting every line.
        // 6: CRC's Response Area ("ra": QF readouts and other readouts, as CRC shows them).
        // ERAMv2 asks for a CRC restart when the running bridge is older than it expects.
        public const int Protocol = 6;
        public const string InPipeName = PipeName + ".In";
        /// <summary>How many apps may read the bridge at the same time.</summary>
        private const int MaxReaders = 8;

        /// <summary>
        /// Where the bridge logs: the folder the app that started CRC gives it (CRCBRIDGE_LOG_DIR, e.g. CRC Companion's),
        /// else ERAMv2's.
        /// </summary>
        private static readonly string Dir = Environment.GetEnvironmentVariable("CRCBRIDGE_LOG_DIR") is { Length: > 0 } d
            ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ERAMv2");
        private static readonly string LogPath = Path.Combine(Dir, "crc-bridge.log");
        private static readonly string SamplePath = Path.Combine(Dir, "crc-bridge-samples.jsonl");
        private static readonly object LogLock = new object();

        private static readonly BlockingCollection<string> Out = new BlockingCollection<string>(new ConcurrentQueue<string>(), 50000);
        private static volatile bool _connected;
        private static volatile string _status = "STARTING";
        private static string _crcVersion = "";
        private static readonly ConcurrentDictionary<string, int> Samples = new ConcurrentDictionary<string, int>();
        private static readonly List<IDisposable> Subscriptions = new List<IDisposable>();

        public static void Log(string text)
        {
            try
            {
                lock (LogLock)
                {
                    Directory.CreateDirectory(Dir);
                    var fi = new FileInfo(LogPath);
                    if (fi.Exists && fi.Length > 2_000_000) fi.Delete();
                    File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + text + Environment.NewLine);
                }
            }
            catch { }
        }

        public static void Start()
        {
            Log("loaded into " + Environment.ProcessPath + " pid " + Environment.ProcessId);
            try { File.Delete(SamplePath); } catch { }
            new Thread(AttachLoop) { IsBackground = true, Name = "ERAMv2 bridge attach" }.Start();
            new Thread(PipeLoop) { IsBackground = true, Name = "ERAMv2 bridge pipe" }.Start();
            new Thread(SendLoop) { IsBackground = true, Name = "ERAMv2 bridge send" }.Start();
            new Thread(InLoop) { IsBackground = true, Name = "ERAMv2 bridge commands" }.Start();
        }

        // ------------------------------------------------------------------ attaching to CRC

        private static void AttachLoop()
        {
            var started = DateTime.UtcNow;
            string last = "";
            // CRC makes one subscription manager per client session (each profile opened), so keep looking for new ones.
            while (true)
            {
                string why;
                try { why = TryAttach(); }
                catch (Exception e)
                {
                    var inner = e;
                    while (inner is TargetInvocationException && inner.InnerException != null) inner = inner.InnerException;
                    why = "ERROR " + inner.GetType().Name + ": " + inner.Message;
                    if (why != last) Log(inner.ToString());
                }
                if (why != last) { Log("attach: " + why); last = why; }
                if (why.StartsWith("INCOMPATIBLE")) { SetStatus(why); return; }
                if (why.StartsWith("waiting") && (DateTime.UtcNow - started).TotalMinutes > 10) { SetStatus("INCOMPATIBLE: CRC never finished starting (" + why + ")"); return; }
                Thread.Sleep(2000);
            }
        }

        /// <summary>OK / NO SESSION once attached to CRC, waiting... before, INCOMPATIBLE... to give up.</summary>
        private static string TryAttach()
        {
            var asms = AppDomain.CurrentDomain.GetAssemblies();
            var pf = asms.FirstOrDefault(a => a.GetName().Name == "PresentationFramework");
            var crc = asms.FirstOrDefault(a => a.GetName().Name == "CRC");
            if (pf == null || crc == null) return "waiting for CRC to load";
            _crcVersion = crc.GetName().Version?.ToString() ?? "";
            var appType = pf.GetType("System.Windows.Application");
            var app = appType?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (app == null) return "waiting for CRC's application";
            if (app.GetType().FullName != "Vatsim.Nas.Crc.App") return "INCOMPATIBLE: application is " + app.GetType().FullName;
            var dispatcher = appType!.GetProperty("Dispatcher")!.GetValue(app)!;
            string result = "waiting";
            // CRC's objects live on its UI thread: look there.
            Action work = () => result = AttachOnUi(app, appType, crc);
            dispatcher.GetType().GetMethod("Invoke", new[] { typeof(Action) })!.Invoke(dispatcher, new object[] { work });
            return result;
        }

        private static readonly HashSet<object> Attached = new HashSet<object>(ReferenceEqualityComparer.Instance);
        private static Type? _cacheType;
        private static int _probed;
        private static List<string>? _leaves;

        private static string AttachOnUi(object app, Type appType, Assembly crc)
        {
            if (appType.GetProperty("MainWindow")!.GetValue(app) == null) return "waiting for CRC's main window";
            var kernel = app.GetType().GetField("mContainer", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(app);
            if (kernel == null) return "waiting for CRC's container";
            var svcType = crc.GetType("Vatsim.Nas.Crc.Networking.IEntitySubscriptionManager");
            if (svcType == null) return "INCOMPATIBLE: no IEntitySubscriptionManager";
            // Ninject's activation cache holds every live (session-scoped) instance.
            _cacheType ??= AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Ninject.Activation.Caching.ICache")).FirstOrDefault(t => t != null);
            if (_cacheType == null) return "INCOMPATIBLE: no Ninject cache";
            var components = kernel.GetType().GetProperty("Components")?.GetValue(kernel);
            var getComp = components?.GetType().GetMethods().FirstOrDefault(m => m.Name == "Get" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
            var cache = getComp?.MakeGenericMethod(_cacheType).Invoke(components, null);
            if (cache == null) return "INCOMPATIBLE: Ninject cache not found";

            var found = new List<object>();
            FindInstances(cache, svcType, found, new HashSet<object>(ReferenceEqualityComparer.Instance), 0);
            // Diagnostics: ERAMV2_BRIDGE_PROBE=TypeName,... logs how many of each the cache holds (once).
            if (Environment.GetEnvironmentVariable("ERAMV2_BRIDGE_PROBE") is string probe && Attached.Count == 0 && _probed++ == 0)
            {
                _leaves = new List<string>();
                FindInstances(cache, typeof(StartupHook), new List<object>(), new HashSet<object>(ReferenceEqualityComparer.Instance), 0);
                Log($"probe cache {cache.GetType().FullName}: {_leaves.Count} leaves: " + string.Join(", ", _leaves.GroupBy(x => x).OrderByDescending(g => g.Count()).Take(40).Select(g => g.Key + " x" + g.Count())));
                _leaves = null;
                foreach (var name in probe.Split(','))
                    if (crc.GetType(name.Trim()) is Type pt)
                    {
                        var hits = new List<object>();
                        FindInstances(cache, pt, hits, new HashSet<object>(ReferenceEqualityComparer.Instance), 0);
                        Log($"probe {name}: {hits.Count}");
                    }
                    else Log($"probe {name}: no such type");
            }
            // CRC's voice manager: who CRC heard transmitting on your frequencies (what .lasttx reads).
            if (_voice == null && crc.GetType("Vatsim.Nas.Crc.Voice.IVoiceManager") is Type voiceType)
            {
                var voices = new List<object>();
                FindInstances(cache, voiceType, voices, new HashSet<object>(ReferenceEqualityComparer.Instance), 0);
                if (voices.Count > 0)
                {
                    _voice = voices[0];
                    _dispatcher = appType.GetProperty("Dispatcher")!.GetValue(app);
                    Log("voice manager found: " + _voice.GetType().FullName);
                    new Thread(VoiceLoop) { IsBackground = true, Name = "ERAMv2 bridge voice" }.Start();
                }
            }
            // CRC's ERAM MCAs (one per ERAM display): their Feedback Areas carry CRC's answers to entries (REJECT ...).
            if (crc.GetType("Vatsim.Nas.Crc.Ui.Displays.Eram.Input.IMcaManager") is Type mcaType)
            {
                var mcas = new List<object>();
                FindInstances(cache, mcaType, mcas, new HashSet<object>(ReferenceEqualityComparer.Instance), 0);
                lock (McaLock) _mcas = mcas;
                if (mcas.Count > 0 && _mcaThread == null)
                {
                    _dispatcher ??= appType.GetProperty("Dispatcher")!.GetValue(app);
                    Log("ERAM MCA found: " + mcas[0].GetType().FullName);
                    _mcaThread = new Thread(McaLoop) { IsBackground = true, Name = "ERAMv2 bridge MCA" };
                    _mcaThread.Start();
                }
                HookResponseAreas(crc, mcas);
            }
            // CRC's ERAM input managers (one per ERAM display): data block positions from ERAMv2 go through them.
            if (crc.GetType("Vatsim.Nas.Crc.Ui.Displays.Eram.Input.IInputManager") is Type inType)
            {
                var ins = new List<object>();
                FindInstances(cache, inType, ins, new HashSet<object>(ReferenceEqualityComparer.Instance), 0);
                bool first;
                lock (InputLock) { first = _inputs.Count == 0 && ins.Count > 0; _inputs = ins; }
                if (ins.Count > 0) _dispatcher ??= appType.GetProperty("Dispatcher")!.GetValue(app);
                if (first) Log("ERAM input manager found: " + ins[0].GetType().FullName + " x" + ins.Count);
            }
            int added = 0;
            foreach (var mgr in found)
            {
                if (!Attached.Add(mgr)) continue;
                var why = Subscribe(mgr);
                if (why != null) return why;
                added++;
            }
            if (added > 0) Log($"attached to {added} new CRC session(s), {Attached.Count} in all, CRC {_crcVersion}");
            var status = found.Count > 0 ? "OK" : "NO SESSION";
            if (found.Count == 0 && crc.GetType("Vatsim.Nas.Crc.Sessions.ISessionManager") is Type smType)
            {
                // A profile is open but its subscription manager wasn't found: say so (the cache layout changed).
                var sms = new List<object>();
                FindInstances(cache, smType, sms, new HashSet<object>(ReferenceEqualityComparer.Instance), 0);
                if (sms.Count > 0 && Get(sms[0], "IsSessionStarted") is bool started && started) status = "SESSION NOT FOUND";
            }
            if (status != _status) SetStatus(status);
            return status;
        }

        /// <summary>Walks Ninject's cache (dictionaries, multimaps, entries, references) for instances of the type.</summary>
        private static void FindInstances(object o, Type want, List<object> found, HashSet<object> seen, int depth)
        {
            if (depth > 10 || !seen.Add(o)) return;
            var t = o.GetType();
            if (want.IsInstanceOfType(o)) { found.Add(o); return; }
            var ns = t.Namespace ?? "";
            bool ninject = ns.StartsWith("Ninject");
            if (!ninject && !ns.StartsWith("System.Collections") && !t.IsArray && !(t.IsGenericType && t.Name.StartsWith("KeyValuePair"))) { _leaves?.Add(t.FullName ?? t.Name); return; }
            if (t.IsGenericType && t.Name.StartsWith("KeyValuePair"))
            {
                if (t.GetProperty("Value")?.GetValue(o) is object v) FindInstances(v, want, found, seen, depth + 1);
                return;
            }
            if (o is System.Collections.IEnumerable list)
            {
                foreach (var item in list) if (item != null) FindInstances(item, want, found, seen, depth + 1);
                if (!ninject) return;
            }
            for (var bt = t; bt != null && bt != typeof(object); bt = bt.BaseType)
                foreach (var f in bt.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                {
                    if (f.FieldType.IsPrimitive || f.FieldType == typeof(string)) continue;
                    if (f.Name.Contains("Context") || f.Name.Contains("Pipeline") || f.Name.Contains("Kernel") || f.Name.Contains("Settings")) continue;
                    object? v;
                    try { v = f.GetValue(o); } catch { continue; }
                    if (v != null) FindInstances(v, want, found, seen, depth + 1);
                }
            foreach (var p in t.GetProperties(BindingFlags.Instance | BindingFlags.Public))
                if (p.Name == "Instance" && p.GetIndexParameters().Length == 0 && p.GetValue(o) is object inst) FindInstances(inst, want, found, seen, depth + 1);
        }

        /// <summary>Adds the bridge's observer to the manager's received / deleted streams. Null when done.</summary>
        private static string? Subscribe(object mgr)
        {
            int n = 0;
            foreach (var f in mgr.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                var obsIf = f.FieldType.GetInterfaces().Concat(new[] { f.FieldType })
                    .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IObservable<>));
                if (obsIf == null) continue;
                var evtType = obsIf.GetGenericArguments()[0];
                bool received = evtType.Name == "EntityReceivedEvent", deleted = evtType.Name == "EntityDeletedEvent";
                if (!received && !deleted) continue;
                var subject = f.GetValue(mgr);
                if (subject == null) continue;
                Action<object> onNext = received ? OnReceived : OnDeleted;
                var observer = Activator.CreateInstance(typeof(Observer<>).MakeGenericType(evtType), onNext)!;
                var sub = (IDisposable)obsIf.GetMethod("Subscribe")!.Invoke(subject, new[] { observer })!;
                lock (Subscriptions) Subscriptions.Add(sub);
                n++;
            }
            return n < 2 ? "INCOMPATIBLE: found " + n + " of 2 entity streams" : null;
        }

        private sealed class Observer<T> : IObserver<T>
        {
            private readonly Action<object> _next;
            public Observer(Action<object> next) { _next = next; }
            public void OnNext(T value) { try { if (value != null) _next(value); } catch (Exception e) { Log("event: " + e.Message); } }
            public void OnError(Exception error) { Log("stream error: " + error.Message); }
            public void OnCompleted() { }
        }

        private static void SetStatus(string status)
        {
            _status = status;
            Enqueue(Hello());
        }

        private static string Hello() => Json(w =>
        {
            w.WriteString("k", "hello");
            w.WriteNumber("v", Protocol);
            w.WriteString("crc", _crcVersion);
            w.WriteString("status", _status);
        });

        // ------------------------------------------------------------------ events

        private static readonly ConcurrentDictionary<(Type, string), Func<object, object?>?> Getters = new ConcurrentDictionary<(Type, string), Func<object, object?>?>();

        private static object? Get(object o, string name)
        {
            var g = Getters.GetOrAdd((o.GetType(), name), k =>
            {
                var p = k.Item1.GetProperty(k.Item2, BindingFlags.Instance | BindingFlags.Public);
                return p == null ? null : (Func<object, object?>)(x => p.GetValue(x));
            });
            return g?.Invoke(o);
        }

        private static readonly HashSet<string> Kinds = new HashSet<string>
        {
            "EramTargetDto", "EramTrackDto", "StarsTrackDto", "AsdexTargetDto", "AsdexTrackDto", "TowerCabAircraftDto", "GroundTargetDto",
            "FlightPlanDto", "EramDataBlockDto",
        };

        /// <summary>
        /// The latest flight plan line per flight plan (CID, assigned code), kept even while no app reads, so an app that
        /// connects late (CRC Companion restarted, or CRC started by ERAMv2 earlier) still gets every CID at once.
        /// </summary>
        private static readonly ConcurrentDictionary<string, string> Plans = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        private static void OnReceived(object evt)
        {
            var entity = Get(evt, "Entity");
            if (entity == null) return;
            var kind = entity.GetType().Name;
            if (kind == "FlightPlanDto")
            {
                // The flight plan's CID (CRC's computer id): ERAMv2's field D, CRC Companion's CID columns.
                var line = Json(w =>
                {
                    w.WriteString("k", "FlightPlan");
                    Str(w, "id", Get(entity, "Id"));
                    Str(w, "ac", Get(entity, "AircraftId"));
                    Str(w, "cid", Get(entity, "Cid"));
                    Num(w, "code", Get(entity, "AssignedBeaconCode"));
                });
                var key = Get(entity, "Id") as string ?? Get(entity, "AircraftId") as string ?? "";
                if (key.Length > 0) Plans[key] = line;
                Sample(kind, evt, entity);
                Enqueue(line);
                return;
            }
            if (!_connected && Samples.Count >= Kinds.Count) return;
            if (!Kinds.Contains(kind)) return;
            Sample(kind, evt, entity);
            if (!_connected) return;
            var topic = Get(evt, "Topic");
            if (kind == "EramDataBlockDto")
            {
                // Where CRC draws the aircraft's data block (vNAS keeps it per sector): leader direction (numeric keypad,
                // 5 = default) and length (0-3, 5 = default).
                Enqueue(Json(w =>
                {
                    w.WriteString("k", "EramDataBlock");
                    Str(w, "id", Get(entity, "Id"));
                    Str(w, "ac", Get(entity, "AircraftId"));
                    if (Get(entity, "LeaderDirection") is object ld) w.WriteNumber("ldr", Convert.ToInt32(ld));
                    Num(w, "ll", Get(entity, "LeaderLength"));
                }));
                return;
            }
            var loc = Get(entity, "Location");
            double lat = loc == null ? 0 : Convert.ToDouble(Get(loc, "Lat")), lon = loc == null ? 0 : Convert.ToDouble(Get(loc, "Lon"));
            bool track = kind == "EramTrackDto" || kind == "StarsTrackDto";
            if (lat == 0 && lon == 0 && !track) return;
            Enqueue(Json(w =>
            {
                w.WriteString("k", kind.Replace("Dto", ""));
                if (topic != null) { w.WriteString("cat", Get(topic, "Category")?.ToString()); w.WriteString("fac", Get(topic, "FacilityId") as string); }
                Str(w, "id", Get(entity, "Id"));
                Str(w, "ac", Get(entity, "AircraftId"));
                Str(w, "cs", Get(entity, "Callsign"));
                if (lat != 0 || lon != 0) { w.WriteNumber("lat", lat); w.WriteNumber("lon", lon); }
                Num(w, "alt", Get(entity, "AltitudeTrue") ?? Get(entity, "AdjustedAltitude") ?? Get(entity, "Altitude") ?? Get(entity, "ReportedAltitude"));
                Num(w, "gs", Get(entity, "GroundSpeed"));
                Num(w, "trk", Get(entity, "GroundTrack") ?? Get(entity, "TrueGroundTrack"));
                Num(w, "hdg", Get(entity, "TrueHeading"));
                Num(w, "code", Get(entity, "BeaconCode") ?? Get(entity, "ReportedBeaconCode"));
                if (Get(entity, "Owner") is object owner) { Str(w, "own", Get(owner, "Callsign")); Str(w, "osec", Get(owner, "SectorId")); Str(w, "ofac", Get(owner, "FacilityId")); }
                if (Get(entity, "HandoffPeer") is object peer) { Str(w, "hown", Get(peer, "Callsign")); Str(w, "hsec", Get(peer, "SectorId")); Str(w, "hfac", Get(peer, "FacilityId")); }
                if (Get(entity, "IsCorrelated") is bool corr) w.WriteBoolean("corr", corr);
                // ERAM track status: coasting (no target tied to it, e.g. the pilot squawks a code other than the assigned one) or frozen.
                if (kind == "EramTrackDto" && Get(entity, "Status") is object st && st.ToString() is string sts && sts != "Normal") w.WriteString("ts", sts);
                // An ERAM target with no beacon code (transponder off / standby): CRC's FDB shows NONE in field E.
                if (kind == "EramTargetDto" && Get(entity, "BeaconCode") == null) w.WriteBoolean("nocode", true);
                // ERAM pointouts still open: from / to sector, acknowledged.
                if (Get(entity, "Pointouts") is System.Collections.IEnumerable pos)
                {
                    bool any = false;
                    foreach (var po in pos)
                    {
                        if (po == null || Get(po, "IsCleared") is true) continue;
                        if (!any) { w.WriteStartArray("po"); any = true; }
                        w.WriteStartObject();
                        Str(w, "id", Get(po, "Id"));
                        if (Get(po, "From") is object f) { Str(w, "ffac", Get(f, "FacilityId")); Str(w, "fsec", Get(f, "SectorId")); }
                        if (Get(po, "To") is object to) { Str(w, "tfac", Get(to, "FacilityId")); Str(w, "tsec", Get(to, "SectorId")); }
                        if (Get(po, "IsAcknowledged") is true) w.WriteBoolean("ack", true);
                        w.WriteEndObject();
                    }
                    if (any) w.WriteEndArray();
                }
                // CRC's VCI ("on frequency", its `//`): the sectors that have it on.
                if (kind == "EramTrackDto" && Get(entity, "OnFrequencySectorIds") is System.Collections.IEnumerable onf && onf is not string)
                {
                    w.WriteStartArray("onf");
                    foreach (var s in onf) if (s != null) w.WriteStringValue(s.ToString());
                    w.WriteEndArray();
                }
                if (Get(evt, "IsNonCriticalUpdate") is bool nc && nc) w.WriteBoolean("nc", true);
            }));
        }

        private static void OnDeleted(object evt)
        {
            var topic = Get(evt, "Topic");
            var cat = topic == null ? null : Get(topic, "Category")?.ToString();
            if (cat == "FlightPlans" && Get(evt, "Id") is string planId) Plans.TryRemove(planId, out _);
            if (!_connected) return;
            if (cat == null || !(cat.StartsWith("Eram") || cat.StartsWith("Stars") || cat.StartsWith("Asdex") || cat == "TowerCabAircraft" || cat == "GroundTargets" || cat == "FlightPlans")) return;
            Enqueue(Json(w => { w.WriteString("k", "del"); w.WriteString("cat", cat); Str(w, "id", Get(evt, "Id")); }));
        }

        /// <summary>The first few of each kind, written whole to crc-bridge-samples.jsonl (units and ids for checking).</summary>
        private static void Sample(string kind, object evt, object entity)
        {
            int n = Samples.AddOrUpdate(kind, 1, (_, c) => c + 1);
            if (n > 3) return;
            try
            {
                var text = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["at"] = DateTime.UtcNow.ToString("o"), ["kind"] = kind,
                    ["topic"] = Get(evt, "Topic")?.ToString(), ["entity"] = entity,
                }, new JsonSerializerOptions { ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles, MaxDepth = 16 });
                lock (LogLock) File.AppendAllText(SamplePath, text + Environment.NewLine);
            }
            catch (Exception e) { Log("sample " + kind + ": " + e.Message); }
        }

        private static void Str(Utf8JsonWriter w, string name, object? v) { if (v is string s && s.Length > 0) w.WriteString(name, s); }

        private static void Num(Utf8JsonWriter w, string name, object? v)
        {
            if (v == null) return;
            try { w.WriteNumber(name, Math.Round(Convert.ToDouble(v), 2)); } catch { }
        }

        private static string Json(Action<Utf8JsonWriter> body)
        {
            var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                body(w);
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private static void Enqueue(string line)
        {
            if (!_connected && !line.Contains("\"hello\"")) return;
            Out.TryAdd(line);
        }

        // ------------------------------------------------------------------ voice (last transmitter)

        private static object? _voice, _dispatcher;
        private static volatile bool _voiceResend = true;
        /// <summary>Records already passed on: key → whether its end was passed on too.</summary>
        private static readonly Dictionary<string, bool> VoiceSent = new Dictionary<string, bool>();
        /// <summary>How CRC's unspecified-kind times read: null until a live start shows it (true = UTC, false = local).</summary>
        private static bool? _voiceUtc;

        /// <summary>
        /// Every 250 ms, reads CRC's VoiceManager.StationTransmitHistory (frequency → records of the callsigns CRC heard
        /// transmitting, start and end times: the list CRC's .lasttx shows) on CRC's UI thread, and passes on each new
        /// transmission and each end as a "tx" line.
        /// </summary>
        private static void VoiceLoop()
        {
            var invoke = _dispatcher!.GetType().GetMethod("Invoke", new[] { typeof(Action) })!;
            int errors = 0;
            while (true)
            {
                Thread.Sleep(250);
                if (!_connected) { _voiceResend = true; continue; }
                var recs = new List<(int Freq, string Cs, DateTime Start, DateTime? End)>();
                try
                {
                    Action read = () =>
                    {
                        if (Get(_voice!, "StationTransmitHistory") is not System.Collections.IDictionary hist) return;
                        foreach (System.Collections.DictionaryEntry kv in hist)
                        {
                            int freq = Convert.ToInt32(kv.Key);
                            if (kv.Value is not System.Collections.IList list) continue;
                            foreach (var rec in list)
                            {
                                if (rec == null || Get(rec, "Callsign") is not string cs || Get(rec, "StartTime") is not DateTime st) continue;
                                recs.Add((freq, cs, st, Get(rec, "EndTime") as DateTime?));
                            }
                        }
                    };
                    invoke.Invoke(_dispatcher, new object[] { read });
                }
                catch (Exception e)
                {
                    if (errors++ < 5) Log("voice: " + (e.InnerException ?? e).Message);
                    continue;
                }
                if (_voiceResend) { VoiceSent.Clear(); _voiceResend = false; }
                foreach (var r in recs)
                {
                    var key = r.Freq + "|" + r.Cs + "|" + r.Start.Ticks;
                    bool ended = r.End != null;
                    bool known = VoiceSent.TryGetValue(key, out var sentEnd);
                    if (known && sentEnd == ended) continue;
                    if (!known && !ended && r.Start.Kind == DateTimeKind.Unspecified && _voiceUtc == null)
                    {
                        // A transmission that just started: its start time is about now, in UTC or local time.
                        _voiceUtc = Math.Abs((r.Start - DateTime.UtcNow).TotalMinutes) <= Math.Abs((r.Start - DateTime.Now).TotalMinutes);
                        Log("voice times are " + (_voiceUtc.Value ? "UTC" : "local"));
                    }
                    VoiceSent[key] = ended;
                    Enqueue(Json(w =>
                    {
                        w.WriteString("k", "tx");
                        w.WriteNumber("f", r.Freq);
                        w.WriteString("cs", r.Cs);
                        w.WriteNumber("st", new DateTimeOffset(VoiceUtc(r.Start)).ToUnixTimeMilliseconds());
                        if (r.End != null) w.WriteNumber("et", new DateTimeOffset(VoiceUtc(r.End.Value)).ToUnixTimeMilliseconds());
                    }));
                }
                if (VoiceSent.Count > 2000) VoiceSent.Clear();
            }
        }

        private static DateTime VoiceUtc(DateTime d)
        {
            if (d.Kind == DateTimeKind.Utc) return d;
            if (d.Kind == DateTimeKind.Local) return d.ToUniversalTime();
            bool utc = _voiceUtc ?? Math.Abs((d - DateTime.UtcNow).TotalMinutes) <= Math.Abs((d - DateTime.Now).TotalMinutes);
            return utc ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : DateTime.SpecifyKind(d, DateTimeKind.Local).ToUniversalTime();
        }

        // ------------------------------------------------------------------ CRC's Feedback Area

        private static readonly object McaLock = new object();
        private static List<object> _mcas = new List<object>();
        private static Thread? _mcaThread;

        /// <summary>
        /// Every 300 ms, reads each ERAM MCA's Feedback Area (FeedbackArea lines, FeedbackIsError) on CRC's UI thread and
        /// passes on each change as an "fb" line: what CRC answered to an entry (ACCEPT ..., or an error such as a
        /// rejected QT), so ERAMv2 can show it. What is already there when ERAMv2 connects isn't sent.
        /// </summary>
        private static void McaLoop()
        {
            var invoke = _dispatcher!.GetType().GetMethod("Invoke", new[] { typeof(Action) })!;
            var last = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
            bool wasConnected = false;
            int errors = 0;
            while (true)
            {
                Thread.Sleep(300);
                if (!_connected) { wasConnected = false; continue; }
                List<object> mcas;
                lock (McaLock) mcas = _mcas;
                var now = new List<(object Mca, string Text, bool Err)>();
                try
                {
                    Action read = () =>
                    {
                        foreach (var m in mcas)
                        {
                            if (Get(m, "FeedbackArea") is not System.Collections.IEnumerable lines) continue;
                            var text = string.Join("\n", lines.Cast<object?>().Where(x => x != null).Select(x => x!.ToString()));
                            now.Add((m, text, Get(m, "FeedbackIsError") is true));
                        }
                    };
                    invoke.Invoke(_dispatcher, new object[] { read });
                }
                catch (Exception e)
                {
                    if (errors++ < 5) Log("mca: " + (e.InnerException ?? e).Message);
                    continue;
                }
                foreach (var (m, text, err) in now)
                {
                    var key = (err ? "E|" : "A|") + text;
                    bool seen = last.TryGetValue(m, out var was);
                    last[m] = key;
                    if (!wasConnected || (seen && was == key) || text.Length == 0) continue;
                    Enqueue(Json(w => { w.WriteString("k", "fb"); w.WriteBoolean("err", err); w.WriteString("txt", text); }));
                }
                wasConnected = true;
            }
        }

        // ------------------------------------------------------------------ CRC's Response Area

        /// <summary>The ERAM display event scopes whose Response Area the bridge listens to.</summary>
        private static readonly HashSet<int> RaScopes = new HashSet<int>();
        private static bool _raFailed;

        /// <summary>
        /// Listens to each ERAM display's Response Area: CRC publishes what it shows there (a QF readout after a QF or a
        /// middle-click on a data block, and other readouts) as a ResponseAreaUpdateRequested event on its EventBus, in
        /// that display's event scope. The bridge adds one more handler for that event and passes the text on as an
        /// "ra" line, so CRC Companion can add a QF'd flight to its CFR list. Runs on CRC's UI thread (from attach).
        /// </summary>
        private static void HookResponseAreas(Assembly crc, List<object> mcas)
        {
            if (_raFailed) return;
            try
            {
                var bus = crc.GetType("Vatsim.Nas.Crc.Events.EventBus");
                var raType = crc.GetType("Vatsim.Nas.Crc.Events.ResponseAreaUpdateRequested");
                var add = bus?.GetMethod("AddHandler", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    new[] { typeof(int), typeof(Type), typeof(object), typeof(MethodInfo) });
                if (add == null || raType?.GetProperty("Text") == null)
                {
                    _raFailed = true;
                    Log("response area: INCOMPATIBLE (no EventBus.AddHandler / ResponseAreaUpdateRequested)");
                    return;
                }
                var on = typeof(RaSink).GetMethod(nameof(RaSink.On))!;
                // Where CRC's own Response Area views listen: every scope in EventBus.mHandlers with a handler for the event
                // (other than ours).
                var scopes = new List<int>();
                if (bus!.GetField("mHandlers", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null)
                    is System.Collections.IDictionary byScope)
                {
                    var lockObj = bus.GetField("mLock", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null) ?? byScope;
                    lock (lockObj)
                        foreach (System.Collections.DictionaryEntry e in byScope)
                            if (e.Key is int s && e.Value is System.Collections.IDictionary byType && byType.Contains(raType)
                                && byType[raType] is System.Collections.IEnumerable hs
                                && hs.Cast<object>().Any(h => !ReferenceEquals(Get(h, "Subscriber"), RaSink.Instance)))
                                scopes.Add(s);
                }
                foreach (var s in scopes)
                    if (RaScopes.Add(s))
                    {
                        add.Invoke(null, new object[] { s, raType, RaSink.Instance, on });
                        Log("response area: listening on CRC's response area scope " + s);
                    }
                foreach (var m in mcas)
                {
                    // McaManager.EventScope is private; its display context's is public.
                    const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    var scopeObj = m.GetType().GetProperty("EventScope", any)?.GetValue(m)
                        ?? (m.GetType().GetField("mDisplayContext", any)?.GetValue(m) is object ctx ? Get(ctx, "EventScope") : null);
                    if (scopeObj is not int scope)
                    {
                        if (RaScopes.Add(int.MinValue)) Log("response area: INCOMPATIBLE (no EventScope on " + m.GetType().FullName + ")");
                        continue;
                    }
                    if (!RaScopes.Add(scope)) continue;
                    add.Invoke(null, new object[] { scope, raType, RaSink.Instance, on });
                    Log("response area: listening on ERAM display scope " + scope);
                }
            }
            catch (Exception e)
            {
                _raFailed = true;
                Log("response area: " + (e.InnerException ?? e).Message);
            }
        }

        /// <summary>CRC's EventBus calls On with each ResponseAreaUpdateRequested (on CRC's UI thread): queue it and return.</summary>
        public sealed class RaSink
        {
            public static readonly RaSink Instance = new RaSink();
            private int _logged;
            public void On(object evt)
            {
                try
                {
                    if (Get(evt, "Text") is string text && text.Length > 0)
                    {
                        // The first few, so the log shows what CRC's readouts look like.
                        if (_logged < 3) { _logged++; Log("response area: " + text.Replace("\r", "").Replace("\n", " | ")); }
                        Enqueue(Json(w => { w.WriteString("k", "ra"); w.WriteString("txt", text); }));
                    }
                }
                catch (Exception) { /* never disturb CRC */ }
            }
        }

        // ------------------------------------------------------------------ data block positions from ERAMv2

        private static readonly object InputLock = new object();
        private static List<object> _inputs = new List<object>();
        /// <summary>The only entries ERAMv2 may hand to CRC: data block position / leader length + FLID.</summary>
        private static readonly System.Text.RegularExpressions.Regex Allowed =
            new System.Text.RegularExpressions.Regex(@"^([1-9]|/[0-3]|[1-9]/[0-3]) [A-Z0-9]{2,10}$");

        /// <summary>Reads ERAMv2's command lines ({"k":"cmd","txt":"4 AAL123"}) from the pipe ERAMv2.CrcBridge.In.</summary>
        private static void InLoop()
        {
            while (true)
            {
                try
                {
                    // This user's processes only.
                    using var server = new NamedPipeServerStream(InPipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                    server.WaitForConnection();
                    Log("ERAMv2 command pipe connected");
                    using var reader = new StreamReader(server, new UTF8Encoding(false));
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            var e = doc.RootElement;
                            if (e.TryGetProperty("k", out var k) && k.GetString() == "cmd" && e.TryGetProperty("txt", out var txt))
                                RunCommand(txt.GetString() ?? "");
                        }
                        catch (JsonException) { }
                    }
                }
                catch (Exception e) { Log("command pipe: " + e.Message); }
                Thread.Sleep(200);
            }
        }

        /// <summary>
        /// Hands a data block position to CRC's ERAM InputManager.ExecuteCommand on CRC's UI thread, as CRC's own FDB
        /// menus do. With CRC's "invert numeric keypad" on, the direction is flipped first so the block lands where
        /// ERAMv2 shows it.
        /// </summary>
        private static void RunCommand(string text)
        {
            text = text.Trim().ToUpperInvariant();
            if (!Allowed.IsMatch(text)) { Log("command refused: " + text); return; }
            object? im;
            lock (InputLock) im = _inputs.FirstOrDefault();
            var dispatcher = _dispatcher;
            if (im == null || dispatcher == null)
            {
                Enqueue(Json(w => { w.WriteString("k", "fb"); w.WriteBoolean("err", true); w.WriteString("txt", "NO ERAM DISPLAY OPEN"); }));
                return;
            }
            try
            {
                Action run = () =>
                {
                    var gs = im.GetType().GetField("mGeneralSettings", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(im);
                    var line = text;
                    if (gs != null && Get(gs, "InvertNumericKeypadEram") is true && char.IsDigit(line[0]))
                        line = (line[0] switch { '1' => '7', '7' => '1', '2' => '8', '8' => '2', '3' => '9', '9' => '3', var c => c }) + line.Substring(1);
                    var exec = im.GetType().GetMethod("ExecuteCommand", new[] { typeof(string) });
                    if (exec == null) { Log("command: no ExecuteCommand on " + im.GetType().FullName); return; }
                    exec.Invoke(im, new object[] { line });
                };
                dispatcher.GetType().GetMethod("Invoke", new[] { typeof(Action) })!.Invoke(dispatcher, new object[] { run });
            }
            catch (Exception e) { Log("command " + text + ": " + (e.InnerException ?? e).Message); }
        }

        // ------------------------------------------------------------------ pipe to ERAMv2 and CRC Companion

        private static readonly object ReadersLock = new object();
        private static readonly List<(NamedPipeServerStream Pipe, StreamWriter Writer)> Readers = new List<(NamedPipeServerStream, StreamWriter)>();

        /// <summary>
        /// Accepts readers (ERAMv2, CRC Companion: up to <see cref="MaxReaders"/> at once). Each new one gets a hello
        /// and, from then on, every line; it also makes the voice loop send CRC's whole transmit history again.
        /// </summary>
        private static void PipeLoop()
        {
            while (true)
            {
                NamedPipeServerStream? server = null;
                try
                {
                    server = new NamedPipeServerStream(PipeName, PipeDirection.Out, MaxReaders, PipeTransmissionMode.Byte, PipeOptions.None);
                    server.WaitForConnection();
                    var writer = new StreamWriter(server, new UTF8Encoding(false)) { AutoFlush = false };
                    writer.WriteLine(Hello());
                    // Every flight plan CRC already has, so a reader that joins late knows every CID straight away.
                    foreach (var plan in Plans.Values) writer.WriteLine(plan);
                    writer.Flush();
                    int n;
                    lock (ReadersLock)
                    {
                        if (Readers.Count == 0) while (Out.TryTake(out _)) { }   // drop anything queued while nobody listened
                        Readers.Add((server, writer));
                        n = Readers.Count;
                        _connected = true;
                    }
                    server = null;
                    _voiceResend = true;   // the new reader gets CRC's whole transmit history
                    Log("reader connected (" + n + " now)");
                }
                catch (Exception e)
                {
                    Log("pipe: " + e.Message);
                    try { server?.Dispose(); } catch { }
                    Thread.Sleep(200);
                }
            }
        }

        /// <summary>Writes each queued line to every reader (a ping after a quiet second); drops readers that left.</summary>
        private static void SendLoop()
        {
            var batch = new List<string>();
            while (true)
            {
                batch.Clear();
                batch.Add(Out.TryTake(out var first, 1000) ? first : "{\"k\":\"ping\"}");
                while (batch.Count < 2000 && Out.TryTake(out var more)) batch.Add(more);
                lock (ReadersLock)
                {
                    for (int i = Readers.Count - 1; i >= 0; i--)
                    {
                        var (pipe, writer) = Readers[i];
                        try
                        {
                            foreach (var line in batch) writer.WriteLine(line);
                            writer.Flush();
                        }
                        catch (Exception)
                        {
                            try { writer.Dispose(); } catch { }
                            try { pipe.Dispose(); } catch { }
                            Readers.RemoveAt(i);
                            Log("reader left (" + Readers.Count + " now)");
                        }
                    }
                    _connected = Readers.Count > 0;
                }
            }
        }
    }
}
