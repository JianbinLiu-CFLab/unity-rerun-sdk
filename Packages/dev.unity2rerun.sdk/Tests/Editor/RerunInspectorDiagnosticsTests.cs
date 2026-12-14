// Copyright (c) 2026 Jianbin Liu and Unity2Rerun contributors.
// SPDX-License-Identifier: Apache-2.0
//
// Module: Tests/Editor
// Purpose: Comprehensive Unity EditMode behavioral tests for Phase 17 Inspector Preflight, safe repairs/Undo, and F3 wiring.

using System.Linq;
using NUnit.Framework;
using Unity.RerunSDK.Core;
using Unity.RerunSDK.Unity;
using Unity.RerunSDK.Unity.Publishers;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Unity.RerunSDK.Editor.Tests
{
    public class RerunInspectorDiagnosticsTests
    {
        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        [TearDown]
        public void TearDown()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        // ---- Manager Preflight & Safe Repairs (with Undo) ----

        [Test]
        public void DefaultManagerProducesNoWarningsOrErrors()
        {
            var manager = new GameObject("Rerun").AddComponent<RerunManager>();
            var serialized = new SerializedObject(manager);

            var diagnostics = RerunInspectorDiagnostics.CollectManagerDiagnostics(serialized, manager).ToList();

            Assert.That(diagnostics, Has.None.Matches<RerunInspectorDiagnostic>(
                d => d.Severity != RerunInspectorDiagnosticSeverity.Info));
            Assert.That(diagnostics, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Message.Contains("No preflight issues")));
        }

        [Test]
        public void ManagerDiagnosticsWarnOnBlankApplicationIdAndOutputPathIssuesAndRepairWithUndo()
        {
            var manager = new GameObject("Rerun").AddComponent<RerunManager>();
            var serialized = new SerializedObject(manager);
            serialized.FindProperty("_applicationId").stringValue = "   ";
            serialized.FindProperty("_outputPath").stringValue = "../Packages/dev.unity2rerun.sdk/Recordings/fixed.rrd";
            serialized.ApplyModifiedPropertiesWithoutUndo();

            var diagnostics = RerunInspectorDiagnostics.CollectManagerDiagnostics(serialized, manager).ToList();

            Assert.That(diagnostics, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Warning && d.Message.Contains("Application Id")));
            Assert.That(diagnostics, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Warning &&
                     d.RepairAction == RerunInspectorRepairAction.ResetOutputPath &&
                     d.Message.Contains("package")));
            Assert.That(diagnostics, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Warning && d.Message.Contains("{TIMESTAMP}")));

            // Apply ResetOutputPath repair and verify Undo reverts it.
            var resetDiag = diagnostics.First(d => d.RepairAction == RerunInspectorRepairAction.ResetOutputPath);
            Undo.IncrementCurrentGroup();
            Assert.IsTrue(RerunInspectorDiagnostics.ApplyRepair(serialized, resetDiag));
            serialized.Update();
            Assert.AreEqual(RerunInspectorDiagnostics.DefaultOutputPath, serialized.FindProperty("_outputPath").stringValue);

            Undo.PerformUndo();
            serialized.Update();
            Assert.AreEqual("../Packages/dev.unity2rerun.sdk/Recordings/fixed.rrd", serialized.FindProperty("_outputPath").stringValue);
        }

        [Test]
        public void ManagerDiagnosticsWarnOnLz4WithLiveInvalidEndpointPlaintextRemoteAndCertPin()
        {
            var manager = new GameObject("Rerun").AddComponent<RerunManager>();
            var serialized = new SerializedObject(manager);
            serialized.FindProperty("_outputMode").intValue = (int)RerunOutputMode.FileAndLive;
            serialized.FindProperty("_recordingCompression").intValue = (int)RerunRecordingCompression.Lz4;
            serialized.FindProperty("_liveEndpoint").stringValue = "not-a-valid-endpoint";
            serialized.ApplyModifiedPropertiesWithoutUndo();

            var badEndpointDiags = RerunInspectorDiagnostics.CollectManagerDiagnostics(serialized, manager).ToList();
            Assert.That(badEndpointDiags, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Info && d.Message.Contains("uncompressed")));
            Assert.That(badEndpointDiags, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Warning && d.Message.Contains("Live Endpoint is invalid")));

            // Plaintext non-loopback endpoint rejected by default + pin on non-HTTPS endpoint.
            serialized.FindProperty("_liveEndpoint").stringValue = "rerun+http://10.0.0.5:9876/proxy";
            serialized.FindProperty("_allowInsecureRemoteEndpoint").boolValue = false;
            serialized.FindProperty("_liveExpectedServerCertSha256").stringValue = new string('a', 64);
            serialized.ApplyModifiedPropertiesWithoutUndo();

            var remotePlainDiags = RerunInspectorDiagnostics.CollectManagerDiagnostics(serialized, manager).ToList();
            Assert.That(remotePlainDiags, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Warning && d.Message.Contains("plaintext rerun+http://")));
            Assert.That(remotePlainDiags, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Warning && d.Message.Contains("applies only to TLS")));

            // HTTPS remote endpoint with malformed SHA-256 pin warns; valid 64-char hex pin clears.
            serialized.FindProperty("_liveEndpoint").stringValue = "rerun+https://10.0.0.5:9876/proxy";
            serialized.FindProperty("_liveExpectedServerCertSha256").stringValue = "zz-not-hex";
            serialized.ApplyModifiedPropertiesWithoutUndo();
            var badPinDiags = RerunInspectorDiagnostics.CollectManagerDiagnostics(serialized, manager).ToList();
            Assert.That(badPinDiags, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Warning && d.Message.Contains("64-character hexadecimal")));

            serialized.FindProperty("_liveExpectedServerCertSha256").stringValue =
                "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            serialized.ApplyModifiedPropertiesWithoutUndo();
            var validTlsDiags = RerunInspectorDiagnostics.CollectManagerDiagnostics(serialized, manager).ToList();
            Assert.That(validTlsDiags, Has.None.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Warning));
        }

        [Test]
        public void ManagerDiagnosticsWarnAndRepairViewerPathLiveBudgetsAndRunInBackground()
        {
            var manager = new GameObject("Rerun").AddComponent<RerunManager>();
            // Sidecar bridge present even in FileOnly should warn when _runInBackground is false.
            new GameObject("Control").AddComponent<RerunInteractiveControlBridge>();

            var serialized = new SerializedObject(manager);
            serialized.FindProperty("_viewerExecutablePath").stringValue = "Z:/definitely/missing/rerun.exe";
            serialized.FindProperty("_connectTimeoutMs").intValue = 0;
            serialized.FindProperty("_maxLiveQueueBytes").longValue = 1024;
            serialized.FindProperty("_maxLiveSingleMessageBytes").longValue = 4096;
            serialized.FindProperty("_liveWriteTimeoutMs").intValue = 0;
            serialized.FindProperty("_runInBackground").boolValue = false;
            serialized.ApplyModifiedPropertiesWithoutUndo();

            var diagnostics = RerunInspectorDiagnostics.CollectManagerDiagnostics(serialized, manager).ToList();

            var clearViewer = diagnostics.FirstOrDefault(d => d.RepairAction == RerunInspectorRepairAction.ClearViewerExecutablePath);
            var resetLive = diagnostics.FirstOrDefault(d => d.RepairAction == RerunInspectorRepairAction.ResetLiveDefaults);
            var enableBg = diagnostics.FirstOrDefault(d => d.RepairAction == RerunInspectorRepairAction.EnableRunInBackground);

            Assert.IsNotNull(clearViewer);
            Assert.IsNotNull(resetLive);
            Assert.IsNotNull(enableBg);

            Assert.IsTrue(RerunInspectorDiagnostics.ApplyRepair(serialized, clearViewer));
            Assert.IsTrue(RerunInspectorDiagnostics.ApplyRepair(serialized, resetLive));
            Assert.IsTrue(RerunInspectorDiagnostics.ApplyRepair(serialized, enableBg));

            serialized.Update();
            Assert.AreEqual(string.Empty, serialized.FindProperty("_viewerExecutablePath").stringValue);
            Assert.AreEqual(RerunInspectorDiagnostics.DefaultConnectTimeoutMs, serialized.FindProperty("_connectTimeoutMs").intValue);
            Assert.AreEqual(RerunInspectorDiagnostics.DefaultReconnectDelayMs, serialized.FindProperty("_reconnectDelayMs").intValue);
            Assert.AreEqual(RerunInspectorDiagnostics.DefaultMaxLiveQueueMessages, serialized.FindProperty("_maxLiveQueueMessages").intValue);
            Assert.AreEqual(RerunInspectorDiagnostics.DefaultMaxLiveQueueBytes, serialized.FindProperty("_maxLiveQueueBytes").longValue);
            Assert.AreEqual(RerunInspectorDiagnostics.DefaultMaxLiveSingleMessageBytes, serialized.FindProperty("_maxLiveSingleMessageBytes").longValue);
            Assert.AreEqual(RerunInspectorDiagnostics.DefaultLiveWriteTimeoutMs, serialized.FindProperty("_liveWriteTimeoutMs").intValue);
            Assert.IsTrue(serialized.FindProperty("_runInBackground").boolValue);
        }

        // ---- Shared Publisher Preflight (Manager resolution, Entity Path, Cadence) ----

        [Test]
        public void PublisherDiagnosticsHandleZeroOneAndMultipleManagersWithUndoableAssign()
        {
            var publisher = new GameObject("Text").AddComponent<RerunTextLogPublisher>();
            var serialized = new SerializedObject(publisher);

            // 0 managers -> warning
            var zeroDiags = RerunInspectorDiagnostics.CollectPublisherDiagnostics(serialized, publisher).ToList();
            Assert.That(zeroDiags, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Warning && d.Message.Contains("No RerunManager")));

            // 1 manager -> Info + AssignFoundManager repair
            var managerA = new GameObject("Rerun A").AddComponent<RerunManager>();
            var oneDiags = RerunInspectorDiagnostics.CollectPublisherDiagnostics(serialized, publisher).ToList();
            var assignDiag = oneDiags.FirstOrDefault(d => d.RepairAction == RerunInspectorRepairAction.AssignFoundManager);
            Assert.IsNotNull(assignDiag);

            Undo.IncrementCurrentGroup();
            Assert.IsTrue(RerunInspectorDiagnostics.ApplyRepair(serialized, assignDiag));
            serialized.Update();
            Assert.AreSame(managerA, serialized.FindProperty("_manager").objectReferenceValue);

            Undo.PerformUndo();
            serialized.Update();
            Assert.IsNull(serialized.FindProperty("_manager").objectReferenceValue);

            // 2 managers -> warning and NO silent auto-assign repair
            new GameObject("Rerun B").AddComponent<RerunManager>();
            var multiDiags = RerunInspectorDiagnostics.CollectPublisherDiagnostics(serialized, publisher).ToList();
            Assert.That(multiDiags, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Warning && d.Message.Contains("Multiple RerunManager")));
            Assert.That(multiDiags, Has.None.Matches<RerunInspectorDiagnostic>(
                d => d.RepairAction == RerunInspectorRepairAction.AssignFoundManager));
        }

        [Test]
        public void PublisherDiagnosticsValidateEntityPathAndHeavyEveryFrameCadence()
        {
            new GameObject("Rerun").AddComponent<RerunManager>();
            var cameraPublisher = new GameObject("Camera Publisher").AddComponent<RerunCameraImagePublisher>();
            var serialized = new SerializedObject(cameraPublisher);
            serialized.FindProperty("_entityPath").stringValue = "world//camera";
            serialized.FindProperty("_publishRateHz").floatValue = 0f;
            serialized.ApplyModifiedPropertiesWithoutUndo();

            var diagnostics = RerunInspectorDiagnostics.CollectPublisherDiagnostics(serialized, cameraPublisher).ToList();
            Assert.That(diagnostics, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Warning && d.Message.Contains("Entity Path is invalid")));
            Assert.That(diagnostics, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Warning && d.Message.Contains("every frame")));

            // Positive cadence + valid explicit path
            serialized.FindProperty("_entityPath").stringValue = "world/camera";
            serialized.FindProperty("_publishRateHz").floatValue = 10f;
            serialized.ApplyModifiedPropertiesWithoutUndo();

            var validDiags = RerunInspectorDiagnostics.CollectPublisherDiagnostics(serialized, cameraPublisher).ToList();
            Assert.That(validDiags, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Info && d.Message.Contains("world/camera")));
            Assert.That(validDiags, Has.Some.Matches<RerunInspectorDiagnostic>(
                d => d.Severity == RerunInspectorDiagnosticSeverity.Info && d.Message.Contains("10 Hz")));
        }

        // ---- Publisher-Specific Preflight Coverage (All 8 Publishers) ----

        [Test]
        public void AllEightPublishersEmitTargetedPreflightDiagnostics()
        {
            new GameObject("Rerun").AddComponent<RerunManager>();

            // 1. TextLog
            var textPub = new GameObject("Text").AddComponent<RerunTextLogPublisher>();
            var textSo = new SerializedObject(textPub);
            textSo.FindProperty("_message").stringValue = " ";
            textSo.FindProperty("_level").stringValue = "BOGUS";
            textSo.ApplyModifiedPropertiesWithoutUndo();
            var textDiags = RerunInspectorDiagnostics.CollectPublisherDiagnostics(textSo, textPub).ToList();
            Assert.That(textDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Message is blank")));
            Assert.That(textDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("INFO, WARN, ERROR")));

            // 2. Scalar (transform source fallback)
            var scalarPub = new GameObject("Scalar").AddComponent<RerunScalarPublisher>();
            var scalarSo = new SerializedObject(scalarPub);
            scalarSo.FindProperty("_source").intValue = (int)RerunScalarSource.TransformPositionX;
            scalarSo.ApplyModifiedPropertiesWithoutUndo();
            var scalarDiags = RerunInspectorDiagnostics.CollectPublisherDiagnostics(scalarSo, scalarPub).ToList();
            Assert.That(scalarDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Scalar Target")));

            // 3. Transform
            var transformPub = new GameObject("Xform").AddComponent<RerunTransformPublisher>();
            var transformDiags = RerunInspectorDiagnostics.CollectPublisherDiagnostics(new SerializedObject(transformPub), transformPub).ToList();
            Assert.That(transformDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Transform Target")));

            // 4. CameraImage
            var camPub = new GameObject("Cam").AddComponent<RerunCameraImagePublisher>();
            var camSo = new SerializedObject(camPub);
            camSo.FindProperty("_width").intValue = 0;
            camSo.FindProperty("_height").intValue = -1;
            camSo.FindProperty("_jpegQuality").intValue = 120;
            camSo.FindProperty("_maxEncodedBytes").intValue = 512;
            camSo.ApplyModifiedPropertiesWithoutUndo();
            var camDiags = RerunInspectorDiagnostics.CollectPublisherDiagnostics(camSo, camPub).ToList();
            Assert.That(camDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Image Width")));
            Assert.That(camDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Image Height")));
            Assert.That(camDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("JPEG Quality")));
            Assert.That(camDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Max Encoded Bytes")));
            Assert.That(camDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Camera.main")));

            // 5. PinholeCamera
            var pinholePub = new GameObject("Pinhole").AddComponent<RerunPinholeCameraPublisher>();
            var pinholeSo = new SerializedObject(pinholePub);
            pinholeSo.FindProperty("_width").intValue = 0;
            pinholeSo.FindProperty("_imagePlaneDistance").floatValue = 0f;
            pinholeSo.FindProperty("_lineWidth").floatValue = 0f;
            pinholeSo.ApplyModifiedPropertiesWithoutUndo();
            var pinholeDiags = RerunInspectorDiagnostics.CollectPublisherDiagnostics(pinholeSo, pinholePub).ToList();
            Assert.That(pinholeDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Pinhole Width")));
            Assert.That(pinholeDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Image Plane Distance")));
            Assert.That(pinholeDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Line Width")));

            // 6. Points3D
            var pointsPub = new GameObject("Points").AddComponent<RerunPoints3DPublisher>();
            var pointsSo = new SerializedObject(pointsPub);
            pointsSo.FindProperty("_pointCount").intValue = 0;
            pointsSo.FindProperty("_cloudRadius").floatValue = 0f;
            pointsSo.FindProperty("_pointRadius").floatValue = 0f;
            pointsSo.ApplyModifiedPropertiesWithoutUndo();
            var pointsDiags = RerunInspectorDiagnostics.CollectPublisherDiagnostics(pointsSo, pointsPub).ToList();
            Assert.That(pointsDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Point Count")));
            Assert.That(pointsDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Cloud Radius")));
            Assert.That(pointsDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Point Radius")));

            // 7. PointCloud
            var cloudPub = new GameObject("Cloud").AddComponent<RerunPointCloudPublisher>();
            var cloudSo = new SerializedObject(cloudPub);
            cloudSo.FindProperty("_useChildrenWhenSourcesEmpty").boolValue = false;
            cloudSo.FindProperty("_defaultRadius").floatValue = 0f;
            cloudSo.ApplyModifiedPropertiesWithoutUndo();
            var cloudDiags = RerunInspectorDiagnostics.CollectPublisherDiagnostics(cloudSo, cloudPub).ToList();
            Assert.That(cloudDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Point Cloud Sources")));
            Assert.That(cloudDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Default Radius")));

            // 8. LaserScan
            var scanPub = new GameObject("Scan").AddComponent<RerunLaserScanPublisher>();
            var scanSo = new SerializedObject(scanPub);
            scanSo.FindProperty("_beamCount").intValue = 1;
            scanSo.FindProperty("_angleMinDegrees").floatValue = 90f;
            scanSo.FindProperty("_angleMaxDegrees").floatValue = -90f;
            scanSo.FindProperty("_rangeMin").floatValue = 5f;
            scanSo.FindProperty("_rangeMax").floatValue = 1f;
            scanSo.FindProperty("_publishPoints").boolValue = false;
            scanSo.FindProperty("_publishLineStrip").boolValue = false;
            scanSo.FindProperty("_pointRadius").floatValue = 0f;
            scanSo.ApplyModifiedPropertiesWithoutUndo();
            var scanDiags = RerunInspectorDiagnostics.CollectPublisherDiagnostics(scanSo, scanPub).ToList();
            Assert.That(scanDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Beam Count")));
            Assert.That(scanDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Angle Max")));
            Assert.That(scanDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Range Max")));
            Assert.That(scanDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("emit no geometry")));
            Assert.That(scanDiags, Has.Some.Matches<RerunInspectorDiagnostic>(d => d.Message.Contains("Point Radius")));
        }

        // ---- Custom Editor Wiring, F3 SerializedProperties, and Edit-Mode Safety ----

        [Test]
        public void CustomEditorsBindExpectedTypesAndAllF3SerializedPropertiesExist()
        {
            var manager = new GameObject("Rerun").AddComponent<RerunManager>();
            var scalar = new GameObject("Scalar").AddComponent<RerunScalarPublisher>();
            var text = new GameObject("Text").AddComponent<RerunTextLogPublisher>();
            var bridge = new GameObject("Control").AddComponent<RerunInteractiveControlBridge>();

            var mgrEditor = UnityEditor.Editor.CreateEditor(manager);
            var scalarEditor = UnityEditor.Editor.CreateEditor(scalar);
            var textEditor = UnityEditor.Editor.CreateEditor(text);
            var bridgeEditor = UnityEditor.Editor.CreateEditor(bridge);

            try
            {
                Assert.IsInstanceOf<RerunManagerEditor>(mgrEditor);
                Assert.IsInstanceOf<RerunScalarPublisherEditor>(scalarEditor);
                Assert.IsInstanceOf<RerunPublisherBaseEditor>(textEditor);
                Assert.IsInstanceOf<RerunInteractiveControlBridgeEditor>(bridgeEditor);

                var mgrSo = new SerializedObject(manager);
                string[] requiredProps =
                {
                    "_applicationId",
                    "_outputMode",
                    "_outputPath",
                    "_recordingCompression",
                    "_recordOnStart",
                    "_runInBackground",
                    "_writeViewCoordinates",
                    "_liveEndpoint",
                    "_autoLaunchViewer",
                    "_viewerExecutablePath",
                    "_allowAttachToExistingViewer",
                    "_allowInsecureRemoteEndpoint",
                    "_liveExpectedServerCertSha256",
                    "_connectTimeoutMs",
                    "_reconnectDelayMs",
                    "_liveWriteTimeoutMs",
                    "_maxLiveQueueMessages",
                    "_maxLiveQueueBytes",
                    "_maxLiveSingleMessageBytes",
                };
                foreach (var propName in requiredProps)
                    Assert.IsNotNull(mgrSo.FindProperty(propName), $"Missing serialized property on RerunManager: {propName}");

                // Bearer token MUST NOT be serialized in Unity scenes/prefabs.
                Assert.IsNull(mgrSo.FindProperty("_liveAuthToken"), "_liveAuthToken must remain runtime-only and non-serialized.");

                // R2 Edit Mode guard verification inside Unity Editor.
                UnityEngine.TestTools.LogAssert.Expect(
                    LogType.Warning,
                    "[RerunControl] Sidecar control server can only be started in Play Mode.");
                bridge.StartServer();
                Assert.AreEqual(string.Empty, bridge.AuthorizedControlUrl);

                // Byte formatter sanity check.
                Assert.AreEqual("512 B", RerunManagerEditor.FormatByteCount(512));
                Assert.AreEqual("1.5 KiB (1536 B)", RerunManagerEditor.FormatByteCount(1536));
                Assert.AreEqual("2 MiB (2097152 B)", RerunManagerEditor.FormatByteCount(2 * 1024 * 1024));
            }
            finally
            {
                Object.DestroyImmediate(mgrEditor);
                Object.DestroyImmediate(scalarEditor);
                Object.DestroyImmediate(textEditor);
                Object.DestroyImmediate(bridgeEditor);
            }
        }

        [Test]
        public void SampleSceneHasNoMissingScriptsAndPreflightRunsCleanly()
        {
            const string sampleScenePath = "Assets/Scenes/SampleScene.unity";
            if (!System.IO.File.Exists(sampleScenePath))
                Assert.Ignore("SampleScene.unity is not present in this host project.");

            var scene = EditorSceneManager.OpenScene(sampleScenePath, OpenSceneMode.Single);
            Assert.IsTrue(scene.IsValid(), "Failed to open SampleScene.unity.");

            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var transform in root.GetComponentsInChildren<Transform>(includeInactive: true))
                {
                    Assert.AreEqual(
                        0,
                        GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(transform.gameObject),
                        $"Missing script detected on GameObject '{transform.name}' in SampleScene.unity.");
                }
            }

            var managers = Object.FindObjectsByType<RerunManager>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            Assert.IsNotEmpty(managers, "Expected at least one RerunManager in SampleScene.unity.");
            foreach (var mgr in managers)
            {
                var diags = RerunInspectorDiagnostics.CollectManagerDiagnostics(new SerializedObject(mgr), mgr);
                Assert.IsNotEmpty(diags);
                var editor = UnityEditor.Editor.CreateEditor(mgr);
                try { Assert.IsInstanceOf<RerunManagerEditor>(editor); }
                finally { Object.DestroyImmediate(editor); }
            }

            var bridges = Object.FindObjectsByType<RerunInteractiveControlBridge>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (var bridge in bridges)
            {
                var so = new SerializedObject(bridge);
                Assert.IsFalse(so.FindProperty("_startOnEnable").boolValue, "SampleScene control bridge must default _startOnEnable to false.");
                var editor = UnityEditor.Editor.CreateEditor(bridge);
                try { Assert.IsInstanceOf<RerunInteractiveControlBridgeEditor>(editor); }
                finally { Object.DestroyImmediate(editor); }
            }

            var publishers = Object.FindObjectsByType<RerunPublisherBase>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (var pub in publishers)
            {
                var diags = RerunInspectorDiagnostics.CollectPublisherDiagnostics(new SerializedObject(pub), pub);
                Assert.IsNotEmpty(diags);
            }
        }

        [Test]
        public void RecordingSmokeWritesNonEmptyRrdUnderBuildDirectory()
        {
            var manager = new GameObject("Rerun Smoke").AddComponent<RerunManager>();
            var so = new SerializedObject(manager);
            so.FindProperty("_outputMode").intValue = (int)RerunOutputMode.FileOnly;
            so.FindProperty("_outputPath").stringValue = "../build/RRD/phase17_editmode_smoke_{TIMESTAMP}.rrd";
            so.ApplyModifiedPropertiesWithoutUndo();

            string resolvedPath = null;
            try
            {
                manager.StartRecording();
                Assert.IsTrue(manager.IsRecording, "Expected RerunManager.StartRecording() to enter recording state.");
                resolvedPath = manager.ResolvedOutputPath;
                Assert.IsFalse(string.IsNullOrEmpty(resolvedPath));
                Assert.IsFalse(
                    resolvedPath.Replace('\\', '/').Contains("/Packages/dev.unity2rerun.sdk/"),
                    $"Expected recording outside package, got: {resolvedPath}");

                manager.LogText("logs/phase17/smoke", "Phase 17 Unity EditMode smoke", "INFO");
                manager.LogScalar("metrics/phase17/smoke", 1.0);
                manager.LogTransform("world/smoke", manager.transform);
                manager.StopRecording();

                Assert.IsFalse(manager.IsRecording);
                Assert.IsTrue(System.IO.File.Exists(resolvedPath), $"Expected .rrd file at {resolvedPath}");
                var bytes = System.IO.File.ReadAllBytes(resolvedPath);
                Assert.Greater(bytes.Length, 64, "Expected non-trivial RRD payload with header, messages, and footer.");
                // RRD magic header starts with "RRF2"
                Assert.AreEqual((byte)'R', bytes[0]);
                Assert.AreEqual((byte)'R', bytes[1]);
                Assert.AreEqual((byte)'F', bytes[2]);
                Assert.AreEqual((byte)'2', bytes[3]);
            }
            finally
            {
                if (manager.IsRecording)
                    manager.StopRecording();
                if (!string.IsNullOrEmpty(resolvedPath) && System.IO.File.Exists(resolvedPath))
                    System.IO.File.Delete(resolvedPath);
            }
        }
    }
}
