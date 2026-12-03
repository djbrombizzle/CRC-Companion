using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using CrcCompanion.Core;

namespace CrcCompanion.Services
{
    /// <summary>
    /// The companion's end of the CRC bridge (src/CrcBridge, shared with ERAMv2). The bridge is loaded into a CRC started
    /// with it (a .NET startup hook set on that one CRC process; CRC's folder is never touched) and passes on what CRC
    /// receives from vNAS over the local pipe "ERAMv2.CrcBridge". The companion only reads it: every flight plan carries
    /// the aircraft's CRC CID, so CIDs come straight from CRC, without a QF. Several apps (ERAMv2, the companion) can
    /// read at once, whichever of them started CRC.
    /// </summary>
    public sealed class CrcBridgeClient : IDisposable
    {
        public const string PipeName = "ERAMv2.CrcBridge";

        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private Thread? _thread;

        public BridgeCids Cids { get; } = new BridgeCids();

        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _readouts = new System.Collections.Concurrent.ConcurrentQueue<string>();

        /// <summary>
        /// What CRC showed in its ERAM Response Area since the last call (QF readouts, from a typed QF or a middle-click
        /// on a data block), oldest first. Needs a bridge of protocol 6 or later.
        /// </summary>
        public List<string> TakeReadouts()
        {
            var list = new List<string>();
            while (_readouts.TryDequeue(out var t)) list.Add(t);
            return list;
        }

        /// <summary>Connected to the bridge's pipe.</summary>
        public bool Connected { get; private set; }
        /// <summary>The bridge's own status from its hello: OK, NO SESSION, waiting..., INCOMPATIBLE: ...; "" before it.</summary>
        public string BridgeStatus { get; private set; } = "";
        public string CrcVersion { get; private set; } = "";
        public int BridgeProtocol { get; private set; }
        /// <summary>The pipe exists but wouldn't take another reader (an older ERAMv2 bridge, which serves one app).</summary>
        public bool Busy { get; private set; }

        /// <summary>Connected and attached to a CRC session.</summary>
        public bool Live => Connected && BridgeStatus == "OK";

        /// <summary>The folder the bridge DLL and its log go in (%LOCALAPPDATA%\CRCCompanion\bridge).</summary>
        public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CRCCompanion", "bridge");

        /// <summary>CRC's program, where CRC installs it (%LOCALAPPDATA%\CRC\Application\CRC.exe), else the running CRC's.</summary>
        public static string CrcExe()
        {
            var std = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CRC", "Application", "CRC.exe");
            if (File.Exists(std)) return std;
            try
            {
                foreach (var p in Process.GetProcessesByName(CrcTyper.ProcessName))
                    using (p) { var path = p.MainModule?.FileName; if (path != null && File.Exists(path)) return path; }
            }
            catch (Exception) { }
            return std;
        }

        public void Start()
        {
            _thread = new Thread(Loop) { IsBackground = true, Name = "CRC bridge reader" };
            _thread.Start();
        }

        /// <summary>One line of status for the tray menu and the troubleshooting docs.</summary>
        public string StatusText
        {
            get
            {
                if (!CrcTyper.CrcRunning) return "CRC NOT RUNNING";
                if (Busy) return "IN USE BY ERAMV2 (OLDER BRIDGE)";
                if (!Connected) return "CRC STARTED WITHOUT THE BRIDGE";
                if (BridgeStatus.StartsWith("INCOMPATIBLE", StringComparison.Ordinal)) return "INCOMPATIBLE WITH THIS CRC";
                if (BridgeStatus == "OK") return "LIVE";
                if (BridgeStatus == "NO SESSION" || BridgeStatus.StartsWith("waiting", StringComparison.OrdinalIgnoreCase)
                    || BridgeStatus == "STARTING" || BridgeStatus.Length == 0) return "WAITING FOR A CRC PROFILE";
                return BridgeStatus.ToUpperInvariant();
            }
        }

        private void Loop()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.In);
                    pipe.Connect(2000);
                    Busy = false;
                    Connected = true;
                    using var reader = new StreamReader(pipe, Encoding.UTF8);
                    string? line;
                    while (!_stop.IsCancellationRequested && (line = reader.ReadLine()) != null)
                    {
                        var r = BridgeReport.Parse(line);
                        if (r == null) continue;
                        if (r.Kind == "hello") { BridgeStatus = r.Status; CrcVersion = r.CrcVersion; BridgeProtocol = r.Protocol; continue; }
                        if (r.Kind == "FlightPlan" || r.Kind == "EramTrack") Cids.Apply(r, DateTime.UtcNow);
                        else if (r.Kind == "ra" && r.Text.Length > 0)
                        {
                            _readouts.Enqueue(r.Text);
                            while (_readouts.Count > 50) _readouts.TryDequeue(out _);
                        }
                    }
                }
                catch (TimeoutException)
                {
                    // The pipe is there but full: an older bridge already serving ERAMv2.
                    Busy = PipeExists();
                }
                catch (IOException) { }
                catch (Exception e) { Program.LogError(e); }
                if (Connected)
                {
                    Connected = false;
                    BridgeStatus = "";
                    Cids.Clear();   // CRC closed (or restarted): its CIDs no longer hold
                }
                _stop.Token.WaitHandle.WaitOne(3000);
            }
        }

        private static bool PipeExists()
        {
            try { return File.Exists(@"\\.\pipe\" + PipeName); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// CrcBridge.dll, written to <see cref="Folder"/> under a name carrying its hash (a running CRC keeps an older one
        /// locked). Older copies that aren't in use are deleted.
        /// </summary>
        public static string ExtractBridge()
        {
            using var s = typeof(CrcBridgeClient).Assembly.GetManifestResourceStream("CrcBridge.dll")
                ?? throw new InvalidOperationException("CrcBridge.dll is not embedded in this build");
            var ms = new MemoryStream();
            s.CopyTo(ms);
            var bytes = ms.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(bytes))[..10];
            Directory.CreateDirectory(Folder);
            var path = Path.Combine(Folder, $"CrcBridge.{hash}.dll");
            if (!File.Exists(path) || new FileInfo(path).Length != bytes.Length) File.WriteAllBytes(path, bytes);
            foreach (var old in Directory.GetFiles(Folder, "CrcBridge.*.dll").Where(f => !string.Equals(f, path, StringComparison.OrdinalIgnoreCase)))
                try { File.Delete(old); } catch (Exception) { /* loaded in a running CRC */ }
            return path;
        }

        /// <summary>Starts CRC with the bridge loaded. Null when started, else why not.</summary>
        public static string? LaunchCrc()
        {
            try
            {
                var exe = CrcExe();
                if (CrcTyper.CrcRunning) return "CRC is already running. Close CRC first, then start it from the companion.";
                if (!File.Exists(exe)) return "CRC wasn't found at " + exe + ".";
                var hook = ExtractBridge();
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) ?? "" };
                psi.Environment["DOTNET_STARTUP_HOOKS"] = hook;
                psi.Environment["CRCBRIDGE_LOG_DIR"] = Folder;
                Process.Start(psi)?.Dispose();
                return null;
            }
            catch (Exception e)
            {
                Program.LogError(e);
                return "CRC couldn't be started: " + e.Message;
            }
        }

        public void Dispose() => _stop.Cancel();
    }
}
