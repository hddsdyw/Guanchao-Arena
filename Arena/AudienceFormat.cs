// Portable read-only contract. Also compiled into the optional .NET Framework
// viewer. No dependency on the match engine, player configuration or WPF.
using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace ArenaProtocol {
    internal sealed class PublicProgress {
        internal readonly string Id, State;
        internal readonly int Sequence, Round, Stage;
        internal readonly long Time;
        internal bool Terminal { get { return State != "live"; } }

        internal PublicProgress(string id, int sequence, int round, int stage, string state, long time) {
            if (!Token(id) || sequence < 1 || sequence > 1000 || round < 0 || round > 30 ||
                stage < 0 || stage > 2 || (round == 0 && (stage != 0 || state == "done")) ||
                (state != "live" && state != "done" && state != "stopped") ||
                time < 1 || time > 253402300799999L) throw new InvalidDataException();
            Id = id;
            Sequence = sequence;
            Round = round;
            Stage = stage;
            State = state;
            Time = time;
        }

        internal static bool Token(string value) {
            Guid token;
            return value != null && value.Length == 32 && Guid.TryParseExact(value,"N",out token)
                && token != Guid.Empty && token.ToString("N") == value;
        }

        internal string Encode() {
            return string.Format(CultureInfo.InvariantCulture,"A1|{0}|{1}|{2}|{3}|{4}|{5}",
                Id,Sequence,Round,Stage,State,Time);
        }

        internal string Signal(string generation,string kind) {
            if(!Token(generation))throw new InvalidDataException();
            switch(kind) {
                case "MatchStarted":case "RoundCompleted":case "GuessStarted":case "OvertimeStarted":
                case "ResultDecided":case "MatchCompleted":case "MatchInterrupted":break;
                default:throw new InvalidDataException();
            }
            if((kind=="MatchCompleted")!=(State=="done") || (kind=="MatchInterrupted")!=(State=="stopped") ||
                (kind=="OvertimeStarted" && Stage==0))throw new InvalidDataException();
            return "M1|"+generation+"|"+kind+"|"+Encode();
        }

        internal static PublicProgress ParseSignal(string line,string generation,string id,out string kind) {
            var parts=line.Split(new[]{'|'},4);
            if(parts.Length!=4 || parts[0]!="M1" || parts[1]!=generation)throw new InvalidDataException();
            kind=parts[2];
            var info=Decode(parts[3],id);
            if(info.Signal(generation,kind)!=line)throw new InvalidDataException();
            return info;
        }

        static int Number(string s) {
            return int.Parse(s, NumberStyles.None, CultureInfo.InvariantCulture);
        }

        internal static PublicProgress Decode(string text, string expectedId) {
            var parts = text.Split('|');
            if (parts.Length != 7 || parts[0] != "A1" || parts[1] != expectedId)
                throw new InvalidDataException();
            var info = new PublicProgress(parts[1], Number(parts[2]), Number(parts[3]), Number(parts[4]),
                parts[5], long.Parse(parts[6], NumberStyles.None, CultureInfo.InvariantCulture));
            if (info.Encode() != text) throw new InvalidDataException();
            return info;
        }

        // All components are constants or validated, lower-case fixed-length GUIDs.
        internal static string Folder(string home) {
            return Path.Combine(home, ".local", "AudienceLink");
        }
        internal static string Folder(string home, string generation) {
            if (!Token(generation)) throw new InvalidDataException();
            return Path.Combine(Folder(home), generation);
        }

        internal static string EventPath(string home, string generation, string id) {
            if (!Token(id) || !Token(generation)) throw new InvalidDataException();
            return Path.Combine(Folder(home, generation), id + ".event");
        }

        internal static void CheckPath(string path) {
            var parts = new System.Collections.Generic.Stack<string>();
            for (var part = Path.GetFullPath(path); part != null; part = Path.GetDirectoryName(part))
                parts.Push(part);
            foreach (var part in parts) {
                try {
                    if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException();
                } catch (FileNotFoundException) {} catch (DirectoryNotFoundException) {}
            }
        }

        internal static string ReadSmall(string file) {
            CheckPath(file);
            using (var input = File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete)) {
                var buf = new byte[161];
                int used = 0;
                while (used < buf.Length) {
                    int n = input.Read(buf,used,buf.Length-used);
                    if (n == 0) break;
                    used += n;
                }
                if (used == 0 || used == buf.Length) throw new InvalidDataException();
                return Encoding.ASCII.GetString(buf,0,used);
            }
        }

        internal static string Active(string home) {
            try {
                var file = Path.Combine(Folder(home),"enabled");
                if (!File.Exists(file)) return "";
                var generation = ReadSmall(file);
                if (!Token(generation)) return "";
                var current = Folder(home,generation);
                CheckPath(current);
                return Directory.Exists(current) ? generation : "";
            } catch (Exception) { return ""; }
        }

        internal static bool HasLineup(string home, string generation) {
            if (!Token(generation)) return false;
            try { return ReadSmall(Path.Combine(Folder(home,generation),"lineup")) == "A1"; }
            catch (Exception) { return false; }
        }

        internal static PublicProgress Read(string home, string generation, string id) {
            return Decode(ReadSmall(EventPath(home,generation,id)),id);
        }
    }
}
