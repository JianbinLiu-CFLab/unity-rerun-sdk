// Copyright (c) 2026 Jianbin Liu and Unity2Rerun contributors.
// SPDX-License-Identifier: Apache-2.0
//
// Module: Runtime/Core
// Purpose: Provides a headless, bounded FileOnly Rerun output facade.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unity.RerunSDK.Encoding;
using Unity.RerunSDK.IO.Rrd;

namespace Unity.RerunSDK.Core
{
    public sealed class RerunOutputSession : IDisposable
    {
        private readonly RerunOutputSessionOptions _options;
        private readonly object _queueGate = new object();
        private readonly ConcurrentQueue<QueuedMessage> _queue = new();
        private readonly ManualResetEventSlim _signal = new(false);
        private readonly ManagedRerunEncoder _encoder;
        private Task _worker;
        private RerunRuntime _runtime;
        private IRerunBackend _backend;
        private FileStream _fileStream;
        private bool _accepting;
        private bool _stopped;
        private long _queueBytes;
        private long _queued;
        private long _written;
        private long _dropped;
        private long _faulted;
        private bool _stopTimedOut;
        private string _lastError = string.Empty;

        public RerunOutputSession(RerunOutputSessionOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _options.Validate();
            _encoder = new ManagedRerunEncoder(_options.RecordingCompression, RerunPayloadTargets.Rrd);

            try
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(_options.RrdPath));
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                _fileStream = new FileStream(
                    _options.RrdPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.Read);
                _backend = new RrdRerunBackend(new RrdWriter(_fileStream));
                _runtime = new RerunRuntime(_options.ApplicationId, _backend);
                _runtime.Start();
                _backend.Write(_encoder.EncodeSetStoreInfoMessage(
                    _runtime.RecordingId,
                    _options.ApplicationId));
                _accepting = true;
                _worker = Task.Factory.StartNew(
                    WorkerLoop,
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }
            catch (Exception exception)
            {
                RecordFault(exception);
                DisposeResources();
            }
        }

        public bool IsRunning => _accepting;

        public RerunOutputDiagnostics Diagnostics
        {
            get
            {
                lock (_queueGate)
                {
                    return new RerunOutputDiagnostics(
                        Interlocked.Read(ref _queued),
                        Interlocked.Read(ref _written),
                        Interlocked.Read(ref _dropped),
                        Interlocked.Read(ref _faulted),
                        _queue.Count,
                        _queueBytes,
                        _accepting,
                        _stopTimedOut,
                        _lastError);
                }
            }
        }

        public bool WriteScalar(
            string entityPath,
            double value,
            RerunTimelineSnapshot snapshot)
        {
            if (string.IsNullOrWhiteSpace(entityPath) || snapshot == null)
                return Reject("Entity path and timeline snapshot are required.");
            return Enqueue(
                () => _encoder.EncodeScalarMessage(
                    _runtime.RecordingId,
                    _options.ApplicationId,
                    entityPath,
                    value,
                    snapshot.Clone().ToEntries()),
                512);
        }

        public bool WriteTextLog(
            string entityPath,
            string text,
            string level,
            RerunTimelineSnapshot snapshot)
        {
            if (string.IsNullOrWhiteSpace(entityPath) || snapshot == null)
                return Reject("Entity path and timeline snapshot are required.");
            return Enqueue(
                () => _encoder.EncodeTextLogMessage(
                    _runtime.RecordingId,
                    _options.ApplicationId,
                    entityPath,
                    text ?? string.Empty,
                    level ?? string.Empty,
                    snapshot.Clone().ToEntries()),
                1024);
        }

        public bool WriteTransform3D(
            string entityPath,
            float tx,
            float ty,
            float tz,
            float qx,
            float qy,
            float qz,
            float qw,
            RerunTimelineSnapshot snapshot)
        {
            if (string.IsNullOrWhiteSpace(entityPath) || snapshot == null)
                return Reject("Entity path and timeline snapshot are required.");
            return Enqueue(
                () => _encoder.EncodeTransform3DMessage(
                    _runtime.RecordingId,
                    _options.ApplicationId,
                    entityPath,
                    tx,
                    ty,
                    tz,
                    qx,
                    qy,
                    qz,
                    qw,
                    snapshot.Clone().ToEntries()),
                1024);
        }

        public bool WriteEncodedImage(
            string entityPath,
            byte[] encodedBytes,
            string mediaType,
            RerunTimelineSnapshot snapshot)
        {
            if (string.IsNullOrWhiteSpace(entityPath)
                || encodedBytes == null
                || encodedBytes.Length == 0
                || snapshot == null)
                return Reject("Entity path, image bytes, and timeline snapshot are required.");
            return Enqueue(
                () =>
                {
                    var immutableBytes = (byte[])encodedBytes.Clone();
                    return _encoder.EncodeEncodedImageMessage(
                        _runtime.RecordingId,
                        _options.ApplicationId,
                        entityPath,
                        immutableBytes,
                        mediaType ?? string.Empty,
                        snapshot.Clone().ToEntries());
                },
                Math.Max(1024L, encodedBytes.LongLength));
        }

        public bool WritePoints3D(
            string entityPath,
            IReadOnlyList<RerunPoint3DValue> points,
            RerunTimelineSnapshot snapshot)
        {
            if (string.IsNullOrWhiteSpace(entityPath)
                || points == null
                || points.Count == 0
                || snapshot == null)
                return Reject("Entity path, points, and timeline snapshot are required.");
            return Enqueue(
                () =>
                {
                    var encodedPoints = new List<RerunPoint3D>(points.Count);
                    for (var index = 0; index < points.Count; index++)
                    {
                        var point = points[index];
                        encodedPoints.Add(new RerunPoint3D(
                            new RerunVec3(point.X, point.Y, point.Z),
                            point.ColorRgba,
                            point.Radius));
                    }
                    return _encoder.EncodePoints3DMessage(
                        _runtime.RecordingId,
                        _options.ApplicationId,
                        entityPath,
                        encodedPoints,
                        snapshot.Clone().ToEntries());
                },
                Math.Max(1024L, (long)points.Count * 32L));
        }

        public void Flush()
        {
            if (!_accepting)
                return;
            _signal.Set();
            var deadline = DateTime.UtcNow.AddMilliseconds(
                _options.ShutdownTimeoutMilliseconds);
            while (true)
            {
                lock (_queueGate)
                {
                    if (_queue.IsEmpty)
                        return;
                }
                if (DateTime.UtcNow >= deadline)
                    return;
                Thread.Sleep(1);
            }
        }

        public void Stop()
        {
            lock (_queueGate)
            {
                if (_stopped)
                    return;
                _accepting = false;
                _signal.Set();
            }

            if (_worker != null
                && !_worker.Wait(_options.ShutdownTimeoutMilliseconds))
            {
                _stopTimedOut = true;
                RecordFault(new TimeoutException("Rerun output worker did not stop within the configured timeout."));
                return;
            }

            try
            {
                _runtime?.Stop();
            }
            catch (Exception exception)
            {
                RecordFault(exception);
            }
            finally
            {
                _stopped = true;
                DisposeResources();
            }
        }

        public void Dispose()
        {
            Stop();
            _signal.Dispose();
        }

        private bool Enqueue(Func<EncodedRerunMessage> encode, long estimate)
        {
            lock (_queueGate)
            {
                if (!_accepting || _stopped || _runtime == null)
                    return Reject("Rerun output session is unavailable.");
                if (_queue.Count >= _options.MaximumQueueMessages
                    || estimate > _options.MaximumQueueBytes - _queueBytes)
                    return Reject("Rerun output queue capacity was exceeded.");
            }

            EncodedRerunMessage message;
            try
            {
                message = encode();
            }
            catch (Exception exception)
            {
                RecordFault(exception);
                return false;
            }

            var bytes = message.RrdPayload?.LongLength ?? 0;
            lock (_queueGate)
            {
                if (!_accepting
                    || _queue.Count >= _options.MaximumQueueMessages
                    || bytes > _options.MaximumQueueBytes - _queueBytes)
                    return Reject("Rerun output queue capacity was exceeded after encoding.");
                _queue.Enqueue(new QueuedMessage(message, bytes));
                _queueBytes += bytes;
                Interlocked.Increment(ref _queued);
                _signal.Set();
                return true;
            }
        }

        private void WorkerLoop()
        {
            while (true)
            {
                QueuedMessage item;
                lock (_queueGate)
                {
                    if (_queue.TryDequeue(out item))
                        _queueBytes -= item.Bytes;
                    else if (!_accepting)
                        return;
                    else
                        item = default;
                }

                if (item.Message.RrdPayload == null)
                {
                    _signal.Wait(50);
                    _signal.Reset();
                    continue;
                }

                try
                {
                    _backend.Write(item.Message);
                    Interlocked.Increment(ref _written);
                }
                catch (Exception exception)
                {
                    RecordFault(exception);
                }
            }
        }

        private bool Reject(string reason)
        {
            Interlocked.Increment(ref _dropped);
            lock (_queueGate)
                _lastError = reason;
            return false;
        }

        private void RecordFault(Exception exception)
        {
            Interlocked.Increment(ref _faulted);
            lock (_queueGate)
                _lastError = exception?.Message ?? "Unknown Rerun output fault.";
        }

        private void DisposeResources()
        {
            _runtime = null;
            _backend = null;
            _fileStream?.Dispose();
            _fileStream = null;
        }

        private readonly struct QueuedMessage
        {
            public QueuedMessage(EncodedRerunMessage message, long bytes)
            {
                Message = message;
                Bytes = bytes;
            }

            public EncodedRerunMessage Message { get; }
            public long Bytes { get; }
        }
    }
}
