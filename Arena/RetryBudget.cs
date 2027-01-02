using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Guanchao.Events {
    // One budget per read-only operation, never around the mutation that led to it.
    // A single monotonic deadline includes the initial attempt and all waits.
    internal sealed class RetryBudget {
        readonly Func<long> elapsed;
        readonly int limit;
        readonly int[] waits;
        int used;
        internal int Used {get{return used;}}
        internal int Remaining {get{return (int)Math.Max(0,limit-elapsed());}}
        internal RetryBudget(int ms,params int[] delays)
            :this(Clock(),ms,delays) {}
        static Func<long> Clock() {
            var sw=Stopwatch.StartNew();
            return ()=>sw.ElapsedMilliseconds;
        }
        internal RetryBudget(Func<long> now,int ms,params int[] delays) {
            elapsed=now;limit=ms;
            waits=delays.Length==0?new[]{500,2000,5000}:delays;
        }
        internal static RetryBudget ForLock() {return new RetryBudget(10000,100,300,800,2000,5000);}
        internal static RetryBudget ForLink() {return new RetryBudget(30000);}
        internal static RetryBudget ForCleanup() {return new RetryBudget(5000,150,500,1500);}
        internal static RetryBudget ForQuota() {return new RetryBudget(60000,500,2000);}
        internal static bool Sharing(IOException e) {
            return e.HResult==unchecked((int)0x80070020) || e.HResult==unchecked((int)0x80070021);
        }
        internal int Take(CancellationToken token) {
            token.ThrowIfCancellationRequested();
            if(used==waits.Length || waits[used]>=Remaining)return -1;
            return waits[used++];
        }
        internal async Task<bool> Pause(CancellationToken token) {
            int delay=Take(token);
            if(delay<0)return false;
            await Task.Delay(delay,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return Remaining>0;
        }
    }
}
