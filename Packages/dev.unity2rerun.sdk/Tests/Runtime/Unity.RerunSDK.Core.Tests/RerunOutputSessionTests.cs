// Copyright (c) 2026 Jianbin Liu and Unity2Rerun contributors.
// SPDX-License-Identifier: Apache-2.0
//
// Module: Tests/Runtime/Unity.RerunSDK.Core.Tests
// Purpose: Verifies the headless FileOnly Rerun output facade.

using System;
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
}
