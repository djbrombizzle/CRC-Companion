using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace CrcCompanion.Core
{
    /// <summary>
    /// CRC CIDs straight from CRC, through the CRC bridge: every flight plan CRC receives from vNAS carries the
    /// aircraft's callsign and CID, so no QF is needed. ERAM tracks add the owning sector. Thread-safe: the bridge
    /// reader fills it, the views read it.
    /// </summary>
    public sealed class BridgeCids
    {
        public sealed class Entry
        {
            public string Callsign { get; init; } = "";
            public string Cid { get; init; } = "";
            /// <summary>Owning sector from CRC's ERAM track ("32"), or "".</summary>
            public string Sector { get; init; } = "";
            public DateTime At { get; init; }
        }

        private readonly object _sync = new object();
        private readonly Dictionary<string, Entry> _byCallsign = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _sectors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public int Count { get { lock (_sync) return _byCallsign.Count; } }

        private int _version;
        /// <summary>Goes up whenever a CID or sector changes, or the list is cleared.</summary>
        public int Version => Volatile.Read(ref _version);

        /// <summary>Every flight with a CID, as it is now.</summary>
        public List<Entry> All() { lock (_sync) return _byCallsign.Values.ToList(); }

        /// <summary>
        /// The flight a readout from CRC's Response Area is about, or null (other readouts, errors). CRC's QF readout is
        /// the time on one line, then CID, callsign with the owning sector, type, code, speed, altitude, route:
        /// "2104\n643 DAL1600(30) B738/L 2642 459 350 KCVG.SILKS6..." A flight whose CID is in the readout too comes
        /// first; else the first word that's a flight CRC or VATSIM knows.
        /// </summary>
        public static string? ReadoutCallsign(string text, Func<string, bool> isFlight, Func<string, string?>? cidOf = null)
        {
            var words = text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(w => w.Trim().ToUpperInvariant()).ToArray();
            // "DAL1600(30)", "APK647*(43)": the callsign without the owning sector or any mark CRC adds after it.
            static string Bare(string w) { int n = 0; while (n < w.Length && char.IsLetterOrDigit(w[n])) n++; return w.Substring(0, n); }
            static bool Shape(string w) => w.Length >= 2 && w.Length <= 10 && char.IsLetter(w[0]) && w.All(char.IsLetterOrDigit);
            var flights = words.Select(Bare).Where(w => Shape(w) && isFlight(w)).ToList();
            if (cidOf != null)
                foreach (var w in flights)
                    if (cidOf(w) is { Length: 3 } cid && words.Contains(cid)) return w;
            return flights.FirstOrDefault();
        }

        /// <summary>Takes a bridge line: flight plans set CIDs, ERAM tracks set the owning sector. True if anything changed.</summary>
        public bool Apply(BridgeReport r, DateTime nowUtc)
        {
            var cs = r.Key.Trim().ToUpperInvariant();
            if (cs.Length == 0) return false;
            lock (_sync)
            {
                if (r.Kind == "FlightPlan")
                {
                    var cid = r.Cid.Trim().ToUpperInvariant();
                    if (cid.Length != 3) return false;
                    if (_byCallsign.TryGetValue(cs, out var old) && old.Cid == cid) return false;
                    // One callsign per CID: vNAS reuses a CID once its flight is gone.
                    foreach (var k in _byCallsign.Where(kv => kv.Value.Cid == cid && !string.Equals(kv.Key, cs, StringComparison.OrdinalIgnoreCase))
                                 .Select(kv => kv.Key).ToList())
                        _byCallsign.Remove(k);
                    _byCallsign[cs] = new Entry { Callsign = cs, Cid = cid, Sector = _sectors.TryGetValue(cs, out var s) ? s : "", At = nowUtc };
                    _version++;
                    return true;
                }
                if (r.Kind == "EramTrack")
                {
                    var sec = r.OwnerSector.Trim().ToUpperInvariant();
                    if (_sectors.TryGetValue(cs, out var was) && was == sec) return false;
                    if (sec.Length == 0) _sectors.Remove(cs); else _sectors[cs] = sec;
                    if (_byCallsign.TryGetValue(cs, out var e))
                    {
                        _byCallsign[cs] = new Entry { Callsign = e.Callsign, Cid = e.Cid, Sector = sec, At = e.At };
                        _version++;
                    }
                    return true;
                }
                return false;
            }
        }

        public Entry? Find(string callsign)
        {
            lock (_sync) return _byCallsign.TryGetValue((callsign ?? "").Trim(), out var e) ? e : null;
        }

        public Entry? FindByCid(string cid)
        {
            cid = (cid ?? "").Trim();
            if (cid.Length == 0) return null;
            lock (_sync) return _byCallsign.Values.FirstOrDefault(e => string.Equals(e.Cid, cid, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>CRC restarted, or the bridge went away: its CIDs no longer hold.</summary>
        public void Clear()
        {
            lock (_sync) { _byCallsign.Clear(); _sectors.Clear(); _version++; }
        }
    }
}
