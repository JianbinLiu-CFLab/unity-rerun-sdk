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
        private string _recordingId = string.Empty;
        private Task _worker;
        private RerunRuntime _runtime;
        private IRerunBackend _backend;
        private FileStream _fileStream;
        private bool _accepting;
        private bool _stopped;
        private bool _abortDrain;
        private bool _signalDisposed;
        private int _resourcesFinalized;
        private long _queueBytes;
        private long _queued;
        private long _written;
        private long _dropped;
        private long _faulted;
        private bool _stopTimedOut;
        private string _lastError = string.Empty;

        public RerunOutputSession(RerunOutputSessionOptions options)
            : this(options, backendFactory: null)
        {
        }

        internal RerunOutputSession(
            RerunOutputSessionOptions options,
            Func<FileStream, IRerunBackend> backendFactory)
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
                _backend = backendFactory != null
                    ? backendFactory(_fileStream)
                    : new RrdRerunBackend(new RrdWriter(_fileStream));
                if (_backend == null)
                    throw new InvalidOperationException("Rerun output backend factory returned null.");
                _runtime = new RerunRuntime(_options.ApplicationId, _backend);
                _recordingId = _runtime.RecordingId;
                _runtime.Start();
                _backend.Write(_encoder.EncodeSetStoreInfoMessage(
                    _recordingId,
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
                FinalizeOwnedResources();
            }
        }

        public bool IsRunning
        {
            get
            {
                lock (_queueGate)
                    return _accepting;
            }
        }

        internal Task WorkerTask => _worker ?? Task.CompletedTask;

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
                    _recordingId,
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
                    _recordingId,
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
            => WriteTransform3D(entityPath, tx, ty, tz, qx, qy, qz, qw, snapshot, null);

        public bool WriteTransform3D(
            string entityPath,
            float tx, float ty, float tz,
            float qx, float qy, float qz, float qw,
            RerunTimelineSnapshot snapshot, string parentFrame)
        {
            if (string.IsNullOrWhiteSpace(entityPath) || snapshot == null)
                return Reject("Entity path and timeline snapshot are required.");
            if (parentFrame != null && string.IsNullOrWhiteSpace(parentFrame))
                return Reject("An explicit parent frame cannot be empty.");
            return Enqueue(
                () => _encoder.EncodeTransform3DMessage(
                    _recordingId,
                    _options.ApplicationId,
                    entityPath,
                    tx,
                    ty,
                    tz,
                    qx,
                    qy,
                    qz,
                    qw,
                    snapshot.Clone().ToEntries(),
                    parentFrame),
                Math.Max(1024L, (parentFrame?.Length ?? 0) * 3L));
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
                        _recordingId,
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
                        _recordingId,
                        _options.ApplicationId,
                        entityPath,
                        encodedPoints,
                        snapshot.Clone().ToEntries());
                },
                Math.Max(1024L, (long)points.Count * 32L));
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        public bool WritePinhole(string entityPath, RerunPinhole pinhole, RerunTimelineSnapshot snapshot)
        {
            if (string.IsNullOrWhiteSpace(entityPath) || snapshot == null
                || pinhole.Width <= 0 || pinhole.Height <= 0
                || pinhole.Fx <= 0 || !IsFinite(pinhole.Fx)
                || pinhole.Fy <= 0 || !IsFinite(pinhole.Fy)
                || !IsFinite(pinhole.Cx) || !IsFinite(pinhole.Cy)
                || !IsFinite(pinhole.LineWidth) || !IsFinite(pinhole.ImagePlaneDistance))
                return Reject("A path, timeline and valid camera intrinsics are required.");
            return Enqueue(() => _encoder.EncodePinholeMessage(
                _recordingId, _options.ApplicationId, entityPath, pinhole, snapshot.Clone().ToEntries()), 1024);
        }

        public bool WriteBoxes3D(
            string entityPath, IReadOnlyList<RerunBox3D> boxes, RerunTimelineSnapshot snapshot)
        {
            if (string.IsNullOrWhiteSpace(entityPath) || boxes == null || boxes.Count == 0 || snapshot == null)
                return Reject("A path, boxes and timeline are required.");
            return Enqueue(() => _encoder.EncodeBoxes3DMessage(
                _recordingId, _options.ApplicationId, entityPath, boxes, snapshot.Clone().ToEntries()),
                Math.Max(1024L, boxes.Count * 48L));
        }

        public bool WriteLineStrips3D(
            string entityPath, IReadOnlyList<RerunLineStrip3D> strips, RerunTimelineSnapshot snapshot)
        {
            if (string.IsNullOrWhiteSpace(entityPath) || strips == null || strips.Count == 0 || snapshot == null)
                return Reject("A path, line strips and timeline are required.");
            var estimate = strips.Count * 32L;
            if (!CanEnqueue(Math.Max(1024L, estimate)))
                return false;
            for (var i = 0; i < strips.Count; i++)
            {
                var count = strips[i].Points?.Count ?? 0;
                if (count < 2)
                    return Reject("Each line strip needs at least two vertices.");
                estimate += (count - 2L) * 12L;
                if (estimate > _options.MaximumQueueBytes)
                    return Reject("Line strips exceed the output queue capacity.");
            }
            return Enqueue(() => _encoder.EncodeLineStrips3DMessage(
                _recordingId, _options.ApplicationId, entityPath, strips, snapshot.Clone().ToEntries()),
                Math.Max(1024L, estimate));
        }

        public void Flush()
        {
            lock (_queueGate)
            {
                if (!_accepting || _signalDisposed)
                    return;
                _signal.Set();
            }

            var deadline = DateTime.UtcNow.AddMilliseconds(
                _options.ShutdownTimeoutMilliseconds);
            while (true)
            {
                lock (_queueGate)
                {
                    if (_queue.IsEmpty || !_accepting)
                        return;
                }
                if (DateTime.UtcNow >= deadline)
                    return;
                Thread.Sleep(1);
            }
        }

        public void Stop()
        {
            Task worker;
            lock (_queueGate)
            {
                if (_stopped || _stopTimedOut)
                    return;
                _accepting = false;
                if (!_signalDisposed)
                    _signal.Set();
                worker = _worker;
            }

            if (worker != null
                && !worker.Wait(_options.ShutdownTimeoutMilliseconds))
            {
                lock (_queueGate)
                {
                    if (!_stopTimedOut)
                    {
                        _stopTimedOut = true;
                        _abortDrain = true;
                        RecordFaultLocked(new TimeoutException(
                            "Rerun output worker did not stop within the configured timeout."));
                        if (!_signalDisposed)
                            _signal.Set();
                    }
                }

                return;
            }

            FinalizeOwnedResources();
        }

        public void Dispose()
        {
            Stop();
        }

        private bool CanEnqueue(long estimate)
        {
            lock (_queueGate)
            {
                if (!_accepting || _stopped || string.IsNullOrEmpty(_recordingId))
                    return Reject("Rerun output session is unavailable.");
                if (_queue.Count >= _options.MaximumQueueMessages
                    || estimate > _options.MaximumQueueBytes - _queueBytes)
                    return Reject("Rerun output queue capacity was exceeded.");
                return true;
            }
        }

        private bool Enqueue(Func<EncodedRerunMessage> encode, long estimate)
        {
            if (!CanEnqueue(estimate))
                return false;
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
                if (!_accepting || _stopped || _signalDisposed)
                    return Reject("Rerun output session is unavailable.");
                if (_queue.Count >= _options.MaximumQueueMessages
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
            try
            {
                while (true)
                {
                    QueuedMessage item;
                    lock (_queueGate)
                    {
                        if (_abortDrain)
                        {
                            DrainAbandonedQueueLocked();
                            break;
                        }

                        if (_queue.TryDequeue(out item))
                        {
                            _queueBytes -= item.Bytes;
                        }
                        else if (!_accepting)
                        {
                            break;
                        }
                        else
                        {
                            _signal.Reset();
                            item = default;
                        }
                    }

                    if (item.Message.RrdPayload == null)
                    {
                        _signal.Wait(50);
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
            finally
            {
                FinalizeOwnedResources();
            }
        }

        private void DrainAbandonedQueueLocked()
        {
            while (_queue.TryDequeue(out var dropped))
            {
                _queueBytes -= dropped.Bytes;
                Interlocked.Increment(ref _dropped);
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
            lock (_queueGate)
                RecordFaultLocked(exception);
        }

        private void RecordFaultLocked(Exception exception)
        {
            Interlocked.Increment(ref _faulted);
            _lastError = exception?.Message ?? "Unknown Rerun output fault.";
        }

        private void FinalizeOwnedResources()
        {
            if (Interlocked.Exchange(ref _resourcesFinalized, 1) != 0)
                return;

            RerunRuntime runtime;
            IRerunBackend backend;
            FileStream fileStream;
            lock (_queueGate)
            {
                _accepting = false;
                runtime = _runtime;
                backend = _backend;
                fileStream = _fileStream;
                _runtime = null;
                _backend = null;
                _fileStream = null;
            }

            try
            {
                runtime?.Stop();
            }
            catch (Exception exception)
            {
                RecordFault(exception);
            }
            finally
            {
                try
                {
                    (backend as IDisposable)?.Dispose();
                }
                catch (Exception exception)
                {
                    RecordFault(exception);
                }

                try
                {
                    fileStream?.Dispose();
                }
                catch (Exception exception)
                {
                    RecordFault(exception);
                }

                lock (_queueGate)
                {
                    _stopped = true;
                    _signalDisposed = true;
                }

                _signal.Dispose();
            }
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
