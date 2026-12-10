using System;
using System.Linq;
using NUnit.Framework;
using System.Reflection;
using UnityEditor;
using UnityEngine;

public class GateGroundAlignmentTests
{
    [Test]
    public void AlignGatesToArea_RunsTrackAlongTableLongSide()
    {
        var gameType = AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(assembly => assembly.GetTypes())
            .First(type => type.Name == "Game");
        var car = new GameObject("Car");
        car.AddComponent<AudioSource>();
        var game = car.AddComponent(gameType);
        var gatesRoot = new GameObject("Gates");
        var positions = new[]
        {
            new Vector3(-1f, 0f, -2f), new Vector3(1f, 0f, -2f),
            new Vector3(1f, 0f, 2f), new Vector3(-1f, 0f, 2f)
        };
        var serialized = new SerializedObject(game);
        for (var i = 0; i < positions.Length; i++)
        {
            var gate = new GameObject($"Gate{i + 1}");
            gate.transform.SetParent(gatesRoot.transform);
            gate.transform.localPosition = positions[i];
            serialized.FindProperty($"gate{i + 1}").objectReferenceValue = gate;
        }
        var cameraObject = new GameObject("Headset");
        cameraObject.tag = "MainCamera";
        cameraObject.AddComponent<Camera>();
        cameraObject.transform.SetPositionAndRotation(
            new Vector3(-3f, 1.6f, 1f), Quaternion.Euler(0f, 123f, 0f));
        Assert.IsTrue(PicoFloorArea.TryCreateRectangle(
            new Vector3(4f, 0.75f, 6f), new Vector2(12f, 8f), 37f, out var rectangle));
        var area = new PicoFloorArea(rectangle.Vertices, useHighestVertexHeight: true,
            surfaceRotation: Quaternion.Euler(15f, 37f, -10f));
        serialized.ApplyModifiedProperties();

        var method = gameType.GetMethod("AlignGatesToArea", BindingFlags.Instance | BindingFlags.NonPublic);
        method.Invoke(game, new object[] { area });

        // Table is 12 x 8 rotated 37 degrees: the track must follow the 12m side (yaw 127),
        // not the surface rotation yaw (37).
        var tableRotation = Quaternion.Euler(0f, 127f, 0f);
        var tableCenter = new Vector3(4f, 0.82f, 6f);
        Assert.Less(Quaternion.Angle(tableRotation, gatesRoot.transform.rotation), 0.01f);
        Assert.Less(Vector3.Distance(new Vector3(4f, 0f, 6f), gatesRoot.transform.position), 0.0001f);
        for (var i = 0; i < positions.Length; i++)
        {
            var gate = (GameObject)serialized.FindProperty($"gate{i + 1}").objectReferenceValue;
            var expectedPosition = tableCenter + tableRotation * positions[i];
            Assert.Less(Vector3.Distance(expectedPosition, gate.transform.position), 0.0001f);
            Assert.Less(Quaternion.Angle(tableRotation, gate.transform.rotation), 0.01f);
        }
        UnityEngine.Object.DestroyImmediate(cameraObject);
        UnityEngine.Object.DestroyImmediate(gatesRoot);
        UnityEngine.Object.DestroyImmediate(car);
    }

    [Test]
    public void AlignGatesToArea_FitsFormationInsideSurface()
    {
        var gameType = AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(assembly => assembly.GetTypes())
            .First(type => type.Name == "Game");
        var car = new GameObject("Car");
        car.AddComponent<AudioSource>();
        var game = car.AddComponent(gameType);
        var gatesRoot = new GameObject("Gates");
        var gates = new[]
        {
            new GameObject("Gate1"), new GameObject("Gate2"),
            new GameObject("Gate3"), new GameObject("Gate4")
        };
        var positions = new[]
        {
            new Vector3(-4f, 0f, -2f), new Vector3(4f, 0f, -2f),
            new Vector3(4f, 0f, 2f), new Vector3(-4f, 0f, 2f)
        };
        var serialized = new SerializedObject(game);
        for (var i = 0; i < gates.Length; i++)
        {
            gates[i].transform.SetParent(gatesRoot.transform);
            gates[i].transform.position = positions[i];
            serialized.FindProperty($"gate{i + 1}").objectReferenceValue = gates[i];
        }
        var area = new PicoFloorArea(new[]
        {
            new Vector3(8f, 0.75f, 19f), new Vector3(12f, 0.75f, 19f),
            new Vector3(12f, 0.75f, 21f), new Vector3(8f, 0.75f, 21f)
        });
        serialized.ApplyModifiedProperties();

        var method = gameType.GetMethod("AlignGatesToArea", BindingFlags.Instance | BindingFlags.NonPublic);
        method.Invoke(game, new object[] { area });

        foreach (var gate in gates)
        {
            Assert.IsTrue(area.ContainsXZ(gate.transform.position));
            Assert.AreEqual(area.SurfaceHeight + 0.1f, gate.transform.position.y, 1e-5f);
        }
        Assert.AreEqual(10f, gatesRoot.transform.position.x, 1e-5f);
        Assert.AreEqual(20f, gatesRoot.transform.position.z, 1e-5f);
        Assert.AreEqual(0.82f, (float)gameType.GetField("groundHeight").GetValue(game), 1e-5f);
        Assert.Less(Vector3.Distance(gates[0].transform.position, gates[1].transform.position), 8f);
        UnityEngine.Object.DestroyImmediate(gatesRoot);
        UnityEngine.Object.DestroyImmediate(car);
    }

    [Test]
    public void AlignGatesToArea_IncludesFlagWhenFittingFormationInsideSurface()
    {
        var gameType = AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(assembly => assembly.GetTypes())
            .First(type => type.Name == "Game");
        var car = new GameObject("Car");
        car.AddComponent<AudioSource>();
        var game = car.AddComponent(gameType);
        var gatesRoot = new GameObject("Gates");
        var gates = new[]
        {
            new GameObject("Gate1"), new GameObject("Gate2"),
            new GameObject("Gate3"), new GameObject("Gate4")
        };
        var flag = new GameObject("Flag");
        flag.transform.SetParent(gatesRoot.transform);
        flag.transform.position = new Vector3(0f, 0f, 1.2f);
        var serialized = new SerializedObject(game);
        serialized.FindProperty("flag").objectReferenceValue = flag;
        for (var i = 0; i < gates.Length; i++)
        {
            gates[i].transform.SetParent(gatesRoot.transform);
            gates[i].transform.position = new Vector3(0f, 0f, i * 0.2f);
            serialized.FindProperty($"gate{i + 1}").objectReferenceValue = gates[i];
        }
        var area = new PicoFloorArea(new[]
        {
            new Vector3(-0.5f, 0.75f, -0.5f), new Vector3(0.5f, 0.75f, -0.5f),
            new Vector3(0.5f, 0.75f, 0.5f), new Vector3(-0.5f, 0.75f, 0.5f)
        });
        serialized.ApplyModifiedProperties();

        var method = gameType.GetMethod("AlignGatesToArea", BindingFlags.Instance | BindingFlags.NonPublic);
        method.Invoke(game, new object[] { area });

        Assert.IsTrue(area.ContainsXZ(flag.transform.position),
            $"Flag at {flag.transform.position} should be fitted inside the table");
        UnityEngine.Object.DestroyImmediate(gatesRoot);
        UnityEngine.Object.DestroyImmediate(car);
    }

    [Test]
    public void AlignGatesToArea_PlacesFlagAtSurfaceHeightInsteadOfGateHeight()
    {
        var gameType = AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(assembly => assembly.GetTypes())
            .First(type => type.Name == "Game");
        var car = new GameObject("Car");
        car.AddComponent<AudioSource>();
        var game = car.AddComponent(gameType);
        var gatesRoot = new GameObject("Gates");
        var flag = new GameObject("Flag");
        flag.transform.SetParent(gatesRoot.transform);
        var serialized = new SerializedObject(game);
        serialized.FindProperty("flag").objectReferenceValue = flag;
        for (var i = 0; i < 4; i++)
        {
            var gate = new GameObject($"Gate{i + 1}");
            gate.transform.SetParent(gatesRoot.transform);
            serialized.FindProperty($"gate{i + 1}").objectReferenceValue = gate;
        }
        var area = new PicoFloorArea(new[]
        {
            new Vector3(-1f, 0.75f, -1f), new Vector3(1f, 0.75f, -1f),
            new Vector3(1f, 0.75f, 1f), new Vector3(-1f, 0.75f, 1f)
        });
        serialized.ApplyModifiedProperties();

        var method = gameType.GetMethod("AlignGatesToArea", BindingFlags.Instance | BindingFlags.NonPublic);
        method.Invoke(game, new object[] { area });

        Assert.AreEqual(area.SurfaceHeight, flag.transform.position.y, 1e-5f);
        UnityEngine.Object.DestroyImmediate(gatesRoot);
        UnityEngine.Object.DestroyImmediate(car);
    }

    [Test]
    public void AlignGatesToArea_ZeroWidthFormationUsesAreaCenter()
    {
        var gameType = AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(assembly => assembly.GetTypes())
            .First(type => type.Name == "Game");
        var car = new GameObject("Car");
        car.AddComponent<AudioSource>();
        var game = car.AddComponent(gameType);
        var gatesRoot = new GameObject("Gates");
        var gates = new[]
        {
            new GameObject("Gate1"), new GameObject("Gate2"),
            new GameObject("Gate3"), new GameObject("Gate4")
        };
        var serialized = new SerializedObject(game);
        for (var i = 0; i < gates.Length; i++)
        {
            gates[i].transform.SetParent(gatesRoot.transform);
            gates[i].transform.position = Vector3.zero;
            serialized.FindProperty($"gate{i + 1}").objectReferenceValue = gates[i];
        }
        var area = new PicoFloorArea(new[]
        {
            new Vector3(-1f, 0.2f, -1f), new Vector3(1f, 0.2f, -1f),
            new Vector3(1f, 0.2f, 1f), new Vector3(-1f, 0.2f, 1f)
        });
        serialized.ApplyModifiedProperties();

        var method = gameType.GetMethod("AlignGatesToArea", BindingFlags.Instance | BindingFlags.NonPublic);
        method.Invoke(game, new object[] { area });

        foreach (var gate in gates)
        {
            Assert.IsFalse(float.IsNaN(gate.transform.position.x));
            Assert.AreEqual(new Vector3(0f, 0.27f, 0f), gate.transform.position);
        }
        UnityEngine.Object.DestroyImmediate(gatesRoot);
        UnityEngine.Object.DestroyImmediate(car);
    }

    [Test]
    public void AlignGatesToArea_ConcaveSurfaceKeepsAllGateCentersInside()
    {
        var gameType = AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(assembly => assembly.GetTypes())
            .First(type => type.Name == "Game");
        var car = new GameObject("Car");
        car.AddComponent<AudioSource>();
        var game = car.AddComponent(gameType);
        var gatesRoot = new GameObject("Gates");
        var gates = new[]
        {
            new GameObject("Gate1"), new GameObject("Gate2"),
            new GameObject("Gate3"), new GameObject("Gate4")
        };
        var serialized = new SerializedObject(game);
        for (var i = 0; i < gates.Length; i++)
        {
            gates[i].transform.SetParent(gatesRoot.transform);
            gates[i].transform.position = new Vector3(i * 2f, 0f, 0f);
            serialized.FindProperty($"gate{i + 1}").objectReferenceValue = gates[i];
        }
        serialized.ApplyModifiedProperties();
        var area = new PicoFloorArea(new[]
        {
            new Vector3(-3f, 0f, -3f), new Vector3(0f, 0f, -3f),
            new Vector3(0f, 0f, 0f), new Vector3(3f, 0f, 0f),
            new Vector3(3f, 0f, 3f), new Vector3(-3f, 0f, 3f)
        });

        var method = gameType.GetMethod("AlignGatesToArea", BindingFlags.Instance | BindingFlags.NonPublic);
        method.Invoke(game, new object[] { area });

        foreach (var gate in gates)
        {
            Assert.IsTrue(area.ContainsXZ(gate.transform.position));
        }
        UnityEngine.Object.DestroyImmediate(gatesRoot);
        UnityEngine.Object.DestroyImmediate(car);
    }

    [Test]
    public void HandleCheckpoint_GateWithoutParticles_DoesNotThrow()
    {
        var gameType = AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(assembly => assembly.GetTypes())
            .First(type => type.Name == "Game");
        var car = new GameObject("Car");
        car.AddComponent<AudioSource>();
        var game = car.AddComponent(gameType);
        var gate = new GameObject("BrickGate");
        var gateCollider = gate.AddComponent<BoxCollider>();
        var serialized = new SerializedObject(game);
        serialized.FindProperty("gate1").objectReferenceValue = gate;
        serialized.ApplyModifiedProperties();
        gameType.GetField("_audioSource", BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(game, car.GetComponent<AudioSource>());
        var method = gameType.GetMethod("HandleCheckpoint", BindingFlags.Instance | BindingFlags.NonPublic);
        var routine = (System.Collections.IEnumerator)method.Invoke(game, new object[] { gateCollider });

        Assert.DoesNotThrow(() => routine.MoveNext());
        Assert.IsFalse(gate.activeSelf);

        UnityEngine.Object.DestroyImmediate(gate);
        UnityEngine.Object.DestroyImmediate(car);
    }

    [Test]
    public void EnableGate_PreservesWorldScaleWithoutChangingParent()
    {
        var gameType = AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(assembly => assembly.GetTypes())
            .First(type => type.Name == "Game");
        var car = new GameObject("Car");
        car.AddComponent<AudioSource>();
        var game = car.AddComponent(gameType);
        var parent = new GameObject("Gates");
        parent.transform.localScale = Vector3.one * 0.25f;
        var original = new GameObject("OldGate");
        original.transform.SetParent(parent.transform, false);
        var prefab = new GameObject("GatePrefab");
        prefab.transform.localScale = Vector3.one * 2f;
        var serialized = new SerializedObject(game);
        serialized.FindProperty("activeGate").objectReferenceValue = prefab;
        serialized.ApplyModifiedProperties();
        gameType.GetField("_audioSource", BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(game, car.GetComponent<AudioSource>());

        var method = gameType.GetMethod("EnableGate", BindingFlags.Instance | BindingFlags.NonPublic);
        var gate = (GameObject)method.Invoke(game, new object[] { original, false, false });

        Assert.IsNull(gate.transform.parent);
        Assert.AreEqual(Vector3.one * 0.25f, gate.transform.lossyScale);
        UnityEngine.Object.DestroyImmediate(gate);
        UnityEngine.Object.DestroyImmediate(original);
        UnityEngine.Object.DestroyImmediate(prefab);
        UnityEngine.Object.DestroyImmediate(parent);
        UnityEngine.Object.DestroyImmediate(car);
    }

    [Test]
    public void EnableGate_UsesDetectedGroundHeight()
    {
        var gameType = AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(assembly => assembly.GetTypes())
            .First(type => type.Name == "Game");
        var car = new GameObject("Car");
        car.AddComponent<AudioSource>();
        var game = car.AddComponent(gameType);
        var serialized = new SerializedObject(game);
        serialized.FindProperty("groundHeight").floatValue = 0.2f;
        serialized.FindProperty("activeGate").objectReferenceValue = new GameObject("GatePrefab");
        serialized.ApplyModifiedProperties();
        gameType.GetField("_audioSource", BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(game, car.GetComponent<AudioSource>());
        var original = new GameObject("OldGate");
        original.transform.position = new Vector3(1f, 2f, 3f);

        var method = gameType.GetMethod("EnableGate", BindingFlags.Instance | BindingFlags.NonPublic);
        var gate = (GameObject)method.Invoke(game, new object[] { original, false, false });

        Assert.AreEqual(0.2f, gate.transform.position.y);
        UnityEngine.Object.DestroyImmediate(gate);
        UnityEngine.Object.DestroyImmediate(original);
        UnityEngine.Object.DestroyImmediate(car);
    }
}
