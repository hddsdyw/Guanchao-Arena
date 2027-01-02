using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

// Watch only changes to the opt-in marker and the current public export.
// File hints discover new matches, cover partial turns and survive a pipe loss.
// A notification never supplies data or a path to open.
namespace ArenaProtocol {
    internal sealed class AudienceSignals : IDisposable {
        readonly List<FileSystemWatcher> watchers=new List<FileSystemWatcher>();
        readonly Action<string> notify;
        readonly string generation;
        int closed;

        internal AudienceSignals(string home,string active,Action<string> post) {
            notify=post;
            generation=active;
            try {
                string dir=PublicProgress.Folder(home);
                string parent=Path.GetDirectoryName(dir)??"";
                if(!Watch(home,".local",false) || !Watch(parent,"AudienceLink",false) ||
                    !Watch(dir,"enabled",true) || !PublicProgress.Token(generation))return;
                Watch(dir,generation,false);
                Watch(PublicProgress.Folder(home,generation),"*",true);
            } catch { Dispose();throw; }
        }

        bool Watch(string folder,string name,bool files) {
            PublicProgress.CheckPath(folder);
            if(!Directory.Exists(folder))return false;
            var watch=new FileSystemWatcher(folder,name);
            watchers.Add(watch);
            watch.NotifyFilter=files?NotifyFilters.FileName|NotifyFilters.LastWrite:NotifyFilters.DirectoryName;
            bool data=name=="*";
            FileSystemEventHandler change=delegate(object s,FileSystemEventArgs e) {Report(data,e.Name??"");};
            watch.Created+=change;
            watch.Deleted+=change;
            watch.Changed+=change;
            watch.Renamed+=delegate(object s,RenamedEventArgs e) {
                if(data)Report(true,e.OldName??"");
                Report(data,e.Name??"");
            };
            watch.Error+=delegate {Report(false,"");};
            watch.EnableRaisingEvents=true;
            return true;
        }
        void Report(bool data,string name) {
            if(Volatile.Read(ref closed)!=0)return;
            if(!data || name=="lineup")notify("");
            else if(name!=null && name.Length==38 && name.EndsWith(".event",StringComparison.Ordinal)) {
                string id=name.Substring(0,32);
                if(PublicProgress.Token(id))notify(id);
            }
        }
        public void Dispose() {
            if(Interlocked.Exchange(ref closed,1)!=0)return;
            foreach(var watch in watchers)watch.Dispose();
        }
    }
}
