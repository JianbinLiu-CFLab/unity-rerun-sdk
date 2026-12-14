// Copyright (c) 2026 Jianbin Liu and Unity2Rerun contributors.
// SPDX-License-Identifier: Apache-2.0
//
// Module: Unity2Rerun/Assets/Tests/Editor
// Purpose: Host-project integration tests verifying SampleScene.unity has no missing scripts and clean Preflight diagnostics.

using System.Linq;
using NUnit.Framework;
using Unity.RerunSDK.Editor;
using Unity.RerunSDK.Unity;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Unity2Rerun.Host.Editor.Tests
{
    public class SampleSceneIntegrationTests
    {
        private SceneSetup[] _savedSceneSetup;
        private bool _capturedSceneSetup;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            _savedSceneSetup = null;
            _capturedSceneSetup = false;

            if (!Application.isBatchMode)
            {
                for (var i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
                {
                    var openScene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                    if (openScene.isDirty || (string.IsNullOrEmpty(openScene.path) && openScene.rootCount > 0))
                    {
                        Assert.Inconclusive(
                            "Save or close dirty/unsaved scenes before running SampleSceneIntegrationTests to avoid discarding unsaved work.");
                    }
                }
            }

            _savedSceneSetup = EditorSceneManager.GetSceneManagerSetup();
            _capturedSceneSetup = true;
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            if (!_capturedSceneSetup)
                return;

            var saved = _savedSceneSetup;
            _savedSceneSetup = null;
            _capturedSceneSetup = false;

            if (saved != null && saved.Any(s => !string.IsNullOrEmpty(s.path)))
            {
                EditorSceneManager.RestoreSceneManagerSetup(saved);
            }
            else
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            }
        }

        [Test]
        public void SampleSceneHasNoMissingScriptsAndCleanPreflightDiagnostics()
        {
            const string sampleScenePath = "Assets/Scenes/SampleScene.unity";
            Assert.IsTrue(System.IO.File.Exists(sampleScenePath), $"Expected host sample scene at {sampleScenePath}");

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
            Assert.AreEqual(1, managers.Length, "Expected exactly one RerunManager in SampleScene.unity.");
            foreach (var mgr in managers)
            {
                var diags = RerunInspectorDiagnostics.CollectManagerDiagnostics(new SerializedObject(mgr), mgr).ToList();
                Assert.IsNotEmpty(diags);
                Assert.That(diags, Has.None.Matches<RerunInspectorDiagnostic>(
                    d => d.Severity == RerunInspectorDiagnosticSeverity.Error),
                    "SampleScene RerunManager must have zero Error diagnostics.");
                Assert.That(diags, Has.None.Matches<RerunInspectorDiagnostic>(
                    d => d.Severity == RerunInspectorDiagnosticSeverity.Warning),
                    $"Unexpected Warning(s) on SampleScene RerunManager: {string.Join("; ", diags.Where(d => d.Severity == RerunInspectorDiagnosticSeverity.Warning).Select(d => d.Message))}");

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
                var diags = RerunInspectorDiagnostics.CollectPublisherDiagnostics(new SerializedObject(pub), pub).ToList();
                Assert.IsNotEmpty(diags);
                Assert.That(diags, Has.None.Matches<RerunInspectorDiagnostic>(
                    d => d.Severity == RerunInspectorDiagnosticSeverity.Error),
                    $"Publisher '{pub.name}' must have zero Error diagnostics.");
                Assert.That(diags, Has.None.Matches<RerunInspectorDiagnostic>(
                    d => d.Severity == RerunInspectorDiagnosticSeverity.Warning),
                    $"Unexpected Warning(s) on SampleScene publisher '{pub.name}': {string.Join("; ", diags.Where(d => d.Severity == RerunInspectorDiagnosticSeverity.Warning).Select(d => d.Message))}");
            }
        }
    }
}
