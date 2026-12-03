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
