// Copyright (c) 2026 Jianbin Liu and Unity2Rerun contributors.
// SPDX-License-Identifier: Apache-2.0
//
// Module: Runtime/Core
// Purpose: Defines options for the headless Rerun output facade.

using System;

namespace Unity.RerunSDK.Core
{
    public sealed class RerunOutputSessionOptions
    {
        public string ApplicationId { get; set; } = "unity2rerun";
        public string RrdPath { get; set; } = string.Empty;
        public RerunRecordingCompression RecordingCompression { get; set; }
        public int MaximumQueueMessages { get; set; } = 256;
        public long MaximumQueueBytes { get; set; } = 16 * 1024 * 1024;
        public int ShutdownTimeoutMilliseconds { get; set; } = 1000;

        internal void Validate()
        {
            if (string.IsNullOrWhiteSpace(ApplicationId))
                throw new ArgumentException(
                    "Application ID cannot be empty.",
                    nameof(ApplicationId));
            if (string.IsNullOrWhiteSpace(RrdPath))
                throw new ArgumentException(
                    "RRD path cannot be empty.",
                    nameof(RrdPath));
            if (MaximumQueueMessages <= 0)
                throw new ArgumentOutOfRangeException(nameof(MaximumQueueMessages));
            if (MaximumQueueBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(MaximumQueueBytes));
            if (ShutdownTimeoutMilliseconds <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(ShutdownTimeoutMilliseconds));
        }
    }
}
