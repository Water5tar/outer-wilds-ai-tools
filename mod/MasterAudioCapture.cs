using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Threading;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed class MasterAudioCapture : MonoBehaviour
    {
        internal static volatile bool Paused;
        private MemoryMappedFile map;
        private MemoryMappedViewAccessor channel;
        private BinaryWriter writer;
        private AudioListener listener;
        private ListenerAudioTap tap;
        private AudioCaptureSession session;
        private string root;
        private int lastError;
        private long command, captureId, blocks;
        private float nextListenerCheck;

        private void Awake()
        {
            root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(MasterAudioCapture).Assembly.Location), "..", "..", ".."));
            map = MemoryMappedFile.CreateOrOpen("Local\\CodexOuterWildsMasterAudio", 64);
            channel = map.CreateViewAccessor();
            command = channel.ReadInt64(0);
            using (var process = Process.GetCurrentProcess()) channel.Write(24, process.Id);
            Report();
        }

        private void LateUpdate()
        {
            long requested = channel.ReadInt64(0);
            if (requested != command && (requested & 1) == 0)
            {
                int action = channel.ReadInt32(8);
                if (requested == channel.ReadInt64(0))
                {
                    command = requested;
                    lastError = 0;
                    try
                    {
                        if (action == 1 && writer == null) StartRecording(requested);
                        if (action == 2 && writer != null) StopRecording();
                    }
                    catch (Exception error)
                    {
                        lastError = 1;
                        UnityEngine.Debug.LogError("[Master audio] " + error.Message);
                        CloseRecording();
                    }
                }
            }
            if (writer != null)
            {
                try
                {
                    if (Time.unscaledTime >= nextListenerCheck)
                    {
                        nextListenerCheck = Time.unscaledTime + 0.25f;
                        ConnectListener();
                    }
                    Drain();
                }
                catch (Exception error)
                {
                    lastError = 1;
                    UnityEngine.Debug.LogError("[Master audio] " + error.Message);
                    CloseRecording();
                }
            }
            Report();
        }

        private void StartRecording(long id)
        {
            int rate = AudioSettings.outputSampleRate;
            writer = new BinaryWriter(new FileStream(Path.Combine(root, "master-audio-" + id + ".dsp"),
                FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536));
            captureId = id;
            blocks = 0;
            writer.Write(Encoding.ASCII.GetBytes("OWAUD01\n"));
            writer.Write(rate);
            session = new AudioCaptureSession(rate);
            nextListenerCheck = 0;
            ConnectListener();
        }

        private void ConnectListener()
        {
            if (listener != null && listener.isActiveAndEnabled && tap != null) return;
            if (tap != null)
            {
                tap.Session = null;
                Destroy(tap);
            }
            tap = null;
            listener = null;
            foreach (AudioListener candidate in FindObjectsOfType<AudioListener>())
            {
                if (!candidate.isActiveAndEnabled) continue;
                listener = candidate;
                tap = listener.gameObject.AddComponent<ListenerAudioTap>();
                tap.Session = session;
                break;
            }
        }

        private void Drain()
        {
            AudioCaptureSession.Block block;
            bool wrote = false;
            while (session.Queue.TryDequeue(out block))
            {
                Interlocked.Decrement(ref session.Pending);
                writer.Write(block.Sample);
                writer.Write(block.Channels);
                writer.Write(block.Paused ? 1 : 0);
                writer.Write(block.Data.Length);
                writer.Write(block.Data);
                blocks++;
                wrote = true;
            }
            if (wrote && Paused) writer.Flush();
        }

        private void StopRecording()
        {
            session.Stop();
            Drain();
            if (session.Dropped != 0) lastError = 2;
            CloseRecording();
        }

        private void CloseRecording()
        {
            if (tap != null)
            {
                tap.Session = null;
                Destroy(tap);
            }
            listener = null;
            tap = null;
            if (session != null) session.Stop();
            session = null;
            if (writer != null) writer.Dispose();
            writer = null;
        }

        private void Report()
        {
            channel.Write(28, writer != null ? 1 : 0);
            channel.Write(32, captureId);
            channel.Write(40, blocks);
            channel.Write(48, lastError);
            channel.Write(16, command);
        }

        private void OnDestroy()
        {
            if (writer != null) StopRecording();
            if (channel != null)
            {
                channel.Write(24, 0);
                channel.Dispose();
            }
            if (map != null) map.Dispose();
        }
    }

    internal sealed class AudioCaptureSession
    {
        internal sealed class Block
        {
            internal long Sample;
            internal int Channels;
            internal bool Paused;
            internal byte[] Data;
        }

        private readonly int rate;
        private readonly object gate = new object();
        private bool active = true;
        private long previousPausedSample = -1;
        internal readonly ConcurrentQueue<Block> Queue = new ConcurrentQueue<Block>();
        internal int Pending, Dropped;

        internal AudioCaptureSession(int sampleRate) { rate = sampleRate; }

        internal void Record(float[] samples, int channels)
        {
            bool paused = MasterAudioCapture.Paused;
            long tick = (long)Math.Round(AudioSettings.dspTime * rate);
            lock (gate)
            {
                if (!active || (paused && previousPausedSample == tick)) return;
                previousPausedSample = paused ? tick : -1;
                if (Pending >= 256)
                {
                    Dropped++;
                    return;
                }
                var pcm = new byte[samples.Length * sizeof(float)];
                Buffer.BlockCopy(samples, 0, pcm, 0, pcm.Length);
                Queue.Enqueue(new Block { Sample = tick, Channels = channels, Paused = paused, Data = pcm });
                Interlocked.Increment(ref Pending);
            }
        }

        internal void Stop() { lock (gate) active = false; }
    }

    [RequireComponent(typeof(AudioListener))]
    internal sealed class ListenerAudioTap : MonoBehaviour
    {
        internal volatile AudioCaptureSession Session;

        private void OnAudioFilterRead(float[] samples, int channels)
        {
            var capture = Session;
            if (capture != null) capture.Record(samples, channels);
        }
    }
}
