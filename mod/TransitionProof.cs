using System;
using System.IO.MemoryMappedFiles;

namespace LocalOuterWildsControl
{
    internal sealed class TransitionProof : IDisposable
    {
        private const int MaxMarks=512;
        private readonly MemoryMappedFile map;
        private readonly MemoryMappedViewAccessor view;
        private int count;

        internal TransitionProof()
        {
            map=MemoryMappedFile.CreateOrOpen("Local\\CodexOuterWildsStepPictures", 24+12*MaxMarks);
            view=map.CreateViewAccessor();
        }

        internal void Begin() { count=0; view.Write(0,0L); }

        internal void Mark(int kind)
        {
            if (count<MaxMarks)
            {
                int at=24+12*count;
                view.Write(at,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                view.Write(at+8,kind);
            }
            if (count<=MaxMarks) count++;
        }

        internal void Publish(long sequence,long blockedMs)
        {
            view.Write(8,blockedMs);
            view.Write(16,count);
            view.Write(0,sequence);
        }

        public void Dispose() { view.Dispose(); map.Dispose(); }
    }
}
