using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Guanchao.Events {
    // Compiled into the standalone spectator and the .NET Framework host.
    // Only status hints travel here. Always use the original read-only endpoint
    // or a validated public cursor for authoritative data.
    internal sealed class ProgressSubscription : IDisposable {
        internal const string Ready = "E1|ready", Lost = "E1|offline";
        static string Sid() {
            using(var who=WindowsIdentity.GetCurrent()){
                var user=who.User;
                if(user==null)throw new UnauthorizedAccessException();
                return user.Value;
            }
        }
        internal static string Workbench(string suffix) {
            return "Guanchao.Events.v1."+Sid()+(string.IsNullOrEmpty(suffix)?"":"."+suffix);
        }
        internal static string Match(string generation,string match) {
            return "Guanchao.Arena.v1."+Sid()+"."+generation+"."+match;
        }

        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly Action<string> post;
        readonly string name;
        readonly Task loop;
        int closed;
        internal bool Ended {get {return loop.IsCompleted;}}

        readonly Action<PipeStream> verify;
        internal ProgressSubscription(string topic,Action<string> receive):this(topic,receive,delegate {}) { }
        internal ProgressSubscription(string topic,Action<string> receive,Action<PipeStream> checkPeer) {
            verify=checkPeer;
            name=topic;
            post=receive;
            loop=Task.Run((Func<Task>)Listen);
        }

        async Task Listen() {
            var token=stop.Token;
            var budget=RetryBudget.ForLink();
            try {
                while(!token.IsCancellationRequested) {
                    bool received=false;
                    try {
                        using(var client=new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Identification))
                        using(token.Register(client.Dispose)) {
                            int timeout=Math.Min(700,budget.Remaining);
                            if(timeout<=0)return;
                            client.Connect(timeout);
                            verify(client);
                            var line=new StringBuilder(240);
                            byte[] bytes=new byte[512];
                            using(var hello=new CancellationTokenSource(Math.Min(3000,budget.Remaining)))
                            using(hello.Token.Register(client.Dispose)){
                                while(!token.IsCancellationRequested) {
                                    int n=await client.ReadAsync(bytes,0,bytes.Length,token).ConfigureAwait(false);
                                    if(n==0) break;
                                    for(int i=0;i<n;i++) {
                                        if(bytes[i]==10) {
                                            string msg=line.ToString();line.Clear();
                                            if(!received) {
                                                if(msg!=Ready) throw new InvalidDataException();
                                                hello.CancelAfter(Timeout.Infinite);
                                                received=true;
                                            } else if(msg==Ready || msg==Lost) throw new InvalidDataException();
                                            if(!token.IsCancellationRequested)post(msg);
                                        } else {
                                            if(bytes[i]<32 || bytes[i]>126 || line.Length>=240)throw new InvalidDataException();
                                            line.Append((char)bytes[i]);
                                        }
                                    }
                                }
                            }
                        }
                    } catch(Exception ex) {
                        if(token.IsCancellationRequested)return;
                        if(!(ex is IOException || ex is TimeoutException || ex is ObjectDisposedException || ex is OperationCanceledException)) {
                            post(Lost); return;
                        }
                    }
                    if(token.IsCancellationRequested)return;
                    if(received && budget.Remaining==0)budget=RetryBudget.ForLink();
                    if(received || budget.Used==0)post(Lost);
                    if(!await budget.Pause(token).ConfigureAwait(false))return;
                }
            } catch(OperationCanceledException) { }
        }
        public void Dispose() {
            if(Interlocked.Exchange(ref closed,1)!=0)return;
            stop.Cancel();
            loop.ContinueWith(t=>{var observed=t.Exception;stop.Dispose();},TaskScheduler.Default);
        }
    }
}
