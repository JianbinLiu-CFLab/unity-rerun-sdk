// Copyright (c) 2026 Jianbin Liu and Unity2Rerun contributors.
// SPDX-License-Identifier: Apache-2.0
//
// Module: Tests/Runtime/Unity.RerunSDK.Core.Tests
// Purpose: Verifies the headless FileOnly Rerun output facade.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Unity.RerunSDK.Core;
using Xunit;

public sealed class RerunOutputSessionTests
{
    [Fact]
    public void FileOnlyWritesKnownScalarsWithBoundedTimelineSnapshots()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "unity2rerun-plan226b-" + Guid.NewGuid().ToString("N") + ".rrd");
        try
        {
            using (var session = new RerunOutputSession(
                       new RerunOutputSessionOptions
                       {
                           ApplicationId = "plan226b",
                           RrdPath = path,
                           MaximumQueueMessages = 128,
                           MaximumQueueBytes = 2 * 1024 * 1024,
                           ShutdownTimeoutMilliseconds = 5000
                       }))
            {
                for (var index = 0; index < 100; index++)
                {
                    Assert.True(session.WriteScalar(
                        "telemetry/plan226b/scalar",
                        index + 0.5,
                        RerunTimelineSnapshot.Create(
                            1_700_000_000_000_000_000L + index,
                            index + 1)));
                }

                session.Flush();
                session.Stop();
                Assert.Equal(0, session.Diagnostics.Dropped);
                Assert.Equal(0, session.Diagnostics.Faulted);
            }

            var inspection = RrdInspector.InspectFile(path);
            Assert.True(inspection.SawStreamFooter);
            Assert.Equal(100, inspection.ArrowMsgCount);
            Assert.True(inspection.IsReleaseEvidenceAccepted);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void QueueAdmissionDropsWithoutBlockingWhenCapacityIsExhausted()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "unity2rerun-plan226b-drop-" + Guid.NewGuid().ToString("N") + ".rrd");
        try
        {
            using var session = new RerunOutputSession(
                new RerunOutputSessionOptions
                {
                    ApplicationId = "plan226b-drop",
                    RrdPath = path,
                    MaximumQueueMessages = 1,
                    MaximumQueueBytes = 512,
                    ShutdownTimeoutMilliseconds = 5000
                });

            var accepted = 0;
            for (var index = 0; index < 20; index++)
            {
                if (session.WriteScalar(
                        "telemetry/plan226b/drop",
                        index,
                        RerunTimelineSnapshot.Create(index + 1)))
                    accepted++;
            }

            session.Stop();
            Assert.InRange(accepted, 0, 20);
            Assert.True(session.Diagnostics.Dropped > 0);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void FileOnlyWritesTransform3DWithTimelineSnapshot()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "unity2rerun-plan226c-transform-"
            + Guid.NewGuid().ToString("N")
            + ".rrd");
        try
        {
            using (var session = new RerunOutputSession(
                       new RerunOutputSessionOptions
                       {
                           ApplicationId = "plan226c-transform",
                           RrdPath = path,
                           ShutdownTimeoutMilliseconds = 5000
                       }))
            {
                Assert.True(session.WriteTransform3D(
                    "telemetry/plan226c/pose",
                    1,
                    2,
                    3,
                    0,
                    0,
                    0,
                    1,
                    RerunTimelineSnapshot.Create(1_700_000_000_000_000_001L, 1)));
                session.Stop();
                Assert.Equal(0, session.Diagnostics.Faulted);
            }

            var inspection = RrdInspector.InspectFile(path);
            Assert.True(inspection.SawStreamFooter);
            Assert.Equal(1, inspection.ArrowMsgCount);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void FileOnlyWritesPointsAndEncodedImage()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "unity2rerun-plan226d-archetypes-"
            + Guid.NewGuid().ToString("N")
            + ".rrd");
        try
        {
            using (var session = new RerunOutputSession(
                       new RerunOutputSessionOptions
                       {
                           ApplicationId = "plan226d-archetypes",
                           RrdPath = path,
                           ShutdownTimeoutMilliseconds = 5000
                       }))
            {
                var snapshot = RerunTimelineSnapshot.Create(1_700_000_000_000_000_002L, 2);
                Assert.True(session.WritePoints3D(
                    "telemetry/plan226d/points",
                    new[] { new RerunPoint3DValue(1, 2, 3, 0xFFFFFFFF, 0.03f) },
                    snapshot));
                Assert.True(session.WriteEncodedImage(
                    "telemetry/plan226d/image",
                    new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 },
                    "image/jpeg",
                    snapshot));
                session.Stop();
                Assert.Equal(0, session.Diagnostics.Faulted);
            }

            var inspection = RrdInspector.InspectFile(path);
            Assert.True(inspection.SawStreamFooter);
            Assert.Equal(2, inspection.ArrowMsgCount);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void EncodedImageExceedingBudgetIsRejectedBeforeCopy()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "unity2rerun-plan226d-image-budget-"
            + Guid.NewGuid().ToString("N")
            + ".rrd");
        try
        {
            using (var session = new RerunOutputSession(
                       new RerunOutputSessionOptions
                       {
                           ApplicationId = "plan226d-image-budget",
                           RrdPath = path,
                           MaximumQueueBytes = 1024,
                           ShutdownTimeoutMilliseconds = 5000
                       }))
            {
                var encodedBytes = new byte[4096];
                Assert.False(session.WriteEncodedImage(
                    "telemetry/plan226d/image-budget",
                    encodedBytes,
                    "image/png",
                    RerunTimelineSnapshot.Create(1, 1)));
                Assert.Equal(1, session.Diagnostics.Dropped);
                session.Stop();
            }
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void PointCloudExceedingBudgetIsRejectedBeforeEnumeration()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "unity2rerun-plan226d-point-budget-"
            + Guid.NewGuid().ToString("N")
            + ".rrd");
        try
        {
            using (var session = new RerunOutputSession(
                       new RerunOutputSessionOptions
                       {
                           ApplicationId = "plan226d-point-budget",
                           RrdPath = path,
                           MaximumQueueBytes = 1024,
                           ShutdownTimeoutMilliseconds = 5000
                       }))
            {
                var points = new ThrowingPointList(128);
                Assert.False(session.WritePoints3D(
                    "telemetry/plan226d/point-budget",
                    points,
                    RerunTimelineSnapshot.Create(1, 1)));
                Assert.Equal(0, points.IndexerCalls);
                Assert.Equal(1, session.Diagnostics.Dropped);
                session.Stop();
            }
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void StoppedSessionRejectsPointCloudBeforeEnumeration()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "unity2rerun-plan226d-stopped-"
            + Guid.NewGuid().ToString("N")
            + ".rrd");
        try
        {
            using (var session = new RerunOutputSession(
                       new RerunOutputSessionOptions
                       {
                           ApplicationId = "plan226d-stopped",
                           RrdPath = path,
                           ShutdownTimeoutMilliseconds = 5000
                       }))
            {
                session.Stop();
                var points = new ThrowingPointList(128);
                Assert.False(session.WritePoints3D(
                    "telemetry/plan226d/stopped",
                    points,
                    RerunTimelineSnapshot.Create(1, 1)));
                Assert.Equal(0, points.IndexerCalls);
                Assert.Equal(1, session.Diagnostics.Dropped);
            }
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    private sealed class ThrowingPointList : IReadOnlyList<RerunPoint3DValue>
    {
        public ThrowingPointList(int count)
        {
            Count = count;
        }

        public int Count { get; }

        public int IndexerCalls { get; private set; }

        public RerunPoint3DValue this[int index]
        {
            get
            {
                IndexerCalls++;
                throw new InvalidOperationException("Point data must not be read after rejection.");
            }
        }

        public IEnumerator<RerunPoint3DValue> GetEnumerator()
        {
            throw new InvalidOperationException("Point data must not be enumerated after rejection.");
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
