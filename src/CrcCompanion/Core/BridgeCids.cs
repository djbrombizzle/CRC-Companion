using System;
using System.Collections.Generic;
using System.Linq;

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

        /// <summary>
        /// The flight a readout from CRC's Response Area is about (a QF readout: "1534 UAL1183 990 B738/L ..."): the first
        /// word of its first line that's a flight CRC or VATSIM knows, or null (other readouts, errors).
        /// </summary>
        public static string? ReadoutCallsign(string text, Func<string, bool> isFlight, Func<string, string?>? cidOf = null)
        {
            static string[] Words(string s) => s.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(w => w.Trim().ToUpperInvariant()).ToArray();
            static bool Shape(string w) => w.Length >= 2 && w.Length <= 10 && char.IsLetter(w[0]) && w.All(char.IsLetterOrDigit);
            var first = text.Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? "";
            foreach (var w in Words(first))
                if (Shape(w) && isFlight(w)) return w;
            // Elsewhere in the readout: only a flight whose CRC CID is in it too, so a fix or remark can't pass for one.
            if (cidOf == null) return null;
            var all = Words(text);
            foreach (var w in all)
                if (Shape(w) && isFlight(w) && cidOf(w) is { Length: 3 } cid && all.Contains(cid)) return w;
            return null;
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
                    return true;
                }
                if (r.Kind == "EramTrack")
                {
                    var sec = r.OwnerSector.Trim().ToUpperInvariant();
                    if (_sectors.TryGetValue(cs, out var was) && was == sec) return false;
                    if (sec.Length == 0) _sectors.Remove(cs); else _sectors[cs] = sec;
                    if (_byCallsign.TryGetValue(cs, out var e))
                        _byCallsign[cs] = new Entry { Callsign = e.Callsign, Cid = e.Cid, Sector = sec, At = e.At };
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
            lock (_sync) { _byCallsign.Clear(); _sectors.Clear(); }
        }
    }
}
