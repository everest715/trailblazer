using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

public class CoinMagnetTests
{
    private GameObject _car;
    private CoinMagnet _magnet;
    private GameObject _coin;
    private GameObject _bomb;

    [SetUp]
    public void SetUp()
    {
        _car = new GameObject("MagnetCar");
        _car.AddComponent<BoxCollider>();
        _magnet = _car.AddComponent<CoinMagnet>();
        _magnet.baseRadius = 0.4f;
        _magnet.referenceTableSize = 1.5f;
        _magnet.minRadiusScale = 0.5f;
        _magnet.maxRadiusScale = 3f;
        _magnet.flightSpeed = 1f;
        _magnet.arcHeight = 0.2f;
        _magnet.scanInterval = 0.02f;

        _coin = CreatePickup("MagnetTestCoin", "Coin");
        _bomb = CreatePickup("MagnetTestBomb", "Bomb");
    }

    [TearDown]
    public void TearDown()
    {
        if (_car != null) Object.DestroyImmediate(_car);
        if (_coin != null) Object.DestroyImmediate(_coin);
        if (_bomb != null) Object.DestroyImmediate(_bomb);
    }

    [Test]
    public void SetTableArea_ScalesRadiusWithTableSize()
    {
        _magnet.SetTableArea(CreateArea(1.5f));
        Assert.AreEqual(0.4f, _magnet.CurrentRadius, 0.001f);

        _magnet.SetTableArea(CreateArea(0.75f));
        Assert.AreEqual(0.2f, _magnet.CurrentRadius, 0.001f);

        _magnet.SetTableArea(CreateArea(9f));
        Assert.AreEqual(1.2f, _magnet.CurrentRadius, 0.001f);
    }

    [Test]
    public void SetTableArea_IgnoresEmptyArea()
    {
        _magnet.SetTableArea(CreateArea(1.5f));
        _magnet.SetTableArea(default);

        Assert.AreEqual(0.4f, _magnet.CurrentRadius, 0.001f);
    }

    [UnityTest]
    public IEnumerator Activate_RefreshesTimerWithoutStacking()
    {
        _magnet.Activate(0.4f);
        yield return new WaitForSeconds(0.2f);
        _magnet.Activate(0.4f);

        Assert.LessOrEqual(_magnet.RemainingTime, 0.45f);
        Assert.Greater(_magnet.RemainingTime, 0.3f);

        yield return new WaitForSeconds(0.6f);
        Assert.IsFalse(_magnet.IsActive);
    }

    [Test]
    public void Deactivate_StopsAttractionAndReportsStateChange()
    {
        var states = new System.Collections.Generic.List<bool>();
        _magnet.ActiveChanged += states.Add;

        _magnet.Activate(1f);
        _magnet.Deactivate();

        Assert.IsFalse(_magnet.IsActive);
        Assert.AreEqual(0f, _magnet.RemainingTime);
        CollectionAssert.AreEqual(new[] { true, false }, states);
    }

    [UnityTest]
    public IEnumerator AttractNearbyCoins_SendsCoinToCarAndScoresOnce()
    {
        var arrivals = 0;
        _magnet.CoinArrived += _ => arrivals++;

        _magnet.Activate(1f, _car.transform);
        Assert.AreEqual(1, _magnet.AttractNearbyCoins());
        Assert.IsNotNull(_coin.GetComponent<CoinMagnetFlight>());

        yield return new WaitForSeconds(0.4f);

        Assert.AreEqual(1, arrivals);
        Assert.IsTrue(_coin == null, "coin should be consumed after arrival");
    }

    [Test]
    public void AttractNearbyCoins_IgnoresBricks()
    {
        var brick = CreatePickup("MagnetTestCoinBrick", "CoinBrick");
        var goldBrick = CreatePickup("MagnetTestGoldBrick", "GoldBrick");
        try
        {
            _magnet.Activate(1f, _car.transform);

            Assert.AreEqual(1, _magnet.AttractNearbyCoins(), "only the real coin should be pulled");
            Assert.IsNull(brick.GetComponent<CoinMagnetFlight>());
            Assert.IsNull(goldBrick.GetComponent<CoinMagnetFlight>());
        }
        finally
        {
            Object.DestroyImmediate(brick);
            Object.DestroyImmediate(goldBrick);
        }
    }

    [Test]
    public void AttractNearbyCoins_IgnoresCoinsOutsideRadius()
    {
        _coin.transform.position = new Vector3(2f, 0f, 0f);

        _magnet.Activate(1f, _car.transform);

        Assert.AreEqual(0, _magnet.AttractNearbyCoins());
        Assert.IsNull(_coin.GetComponent<CoinMagnetFlight>());
    }

    [Test]
    public void AttractNearbyCoins_IgnoresNonCoinTags()
    {
        _coin.SetActive(false);

        _magnet.Activate(1f, _car.transform);

        Assert.AreEqual(0, _magnet.AttractNearbyCoins());
        Assert.IsNull(_bomb.GetComponent<CoinMagnetFlight>());
    }

    [UnityTest]
    public IEnumerator AttractNearbyCoins_FartherCoinTakesLongerAtSameSpeed()
    {
        _coin.transform.position = new Vector3(0.1f, 0f, 0f);
        var farCoin = CreatePickup("MagnetTestFarCoin", "Coin");
        farCoin.transform.position = new Vector3(0.35f, 0f, 0f);
        try
        {
            _magnet.Activate(1f, _car.transform);
            Assert.AreEqual(2, _magnet.AttractNearbyCoins());
            _magnet.Deactivate();

            yield return new WaitForSeconds(0.2f);

            Assert.IsTrue(_coin == null, "near coin should arrive after about 0.1 seconds");
            Assert.IsFalse(farCoin == null, "far coin should still be flying");

            yield return new WaitForSeconds(0.25f);

            Assert.IsTrue(farCoin == null, "far coin should arrive after about 0.35 seconds");
        }
        finally
        {
            if (farCoin != null) Object.DestroyImmediate(farCoin);
        }
    }

    [UnityTest]
    public IEnumerator Flight_DisablesCollidersAndHomesOnMovingCar()
    {
        _magnet.Activate(1f, _car.transform);
        _magnet.AttractNearbyCoins();

        var flight = _coin.GetComponent<CoinMagnetFlight>();
        Assert.IsNotNull(flight);
        Assert.IsTrue(flight.IsFlying);
        Assert.IsFalse(_coin.GetComponent<Collider>().enabled);

        _car.transform.position = new Vector3(0f, 0f, 0.5f);
        yield return new WaitForSeconds(0.1f);

        Assert.Less(Vector3.Distance(_coin.transform.position, _car.transform.position), 0.5f);

        yield return new WaitForSeconds(0.3f);
        Assert.IsTrue(_coin == null, "coin should be consumed after arrival");
    }

    private static GameObject CreatePickup(string name, string tag)
    {
        var pickup = new GameObject(name)
        {
            tag = tag
        };
        pickup.transform.position = new Vector3(0.2f, 0f, 0f);
        pickup.AddComponent<BoxCollider>();
        return pickup;
    }

    private static PicoFloorArea CreateArea(float size)
    {
        var half = size * 0.5f;
        return new PicoFloorArea(new[]
        {
            new Vector3(-half, 0f, -half),
            new Vector3(half, 0f, -half),
            new Vector3(half, 0f, half),
            new Vector3(-half, 0f, half)
        });
    }
}

#if UNITY_EDITOR
public class MagnetPowerUpPrefabTests
{
    private const string PrefabPath = "Assets/Prefabs/MMagnet Coin.prefab";

    [Test]
    public void Prefab_HasMagnetTagAndCollisionFeedback()
    {
        var prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);

        Assert.IsNotNull(prefab, $"Missing prefab: {PrefabPath}");
        Assert.AreEqual("Magnet", prefab.tag);

        var effect = prefab.GetComponent<CollisionEffect>();
        Assert.IsNotNull(effect, $"Missing CollisionEffect: {PrefabPath}");
        Assert.IsNotNull(effect.effectSound, "magnet pickup needs its own sound");
        Assert.AreEqual(0f, effect.dropChance, 0.001f);
    }

    [TestCase("Assets/Prefabs/MBrick Coin.prefab", "CoinBrick")]
    [TestCase("Assets/Prefabs/MCubeRound_Gold Coin.prefab", "GoldBrick")]
    public void BrickPrefabs_UseBrickTagsInsteadOfCoinTags(string path, string expectedTag)
    {
        var prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(path);

        Assert.IsNotNull(prefab, $"Missing prefab: {path}");
        Assert.AreEqual(expectedTag, prefab.tag,
            "bricks must not carry the Coin tag, otherwise the magnet eats them");
    }

    [Test]
    public void CoinPrefab_KeepsCoinTag()
    {
        const string path = "Assets/Prefabs/MCoin 1.prefab";
        var prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(path);

        Assert.IsNotNull(prefab, $"Missing prefab: {path}");
        Assert.AreEqual("Coin", prefab.tag, "the magnet needs real coins to keep the Coin tag");
    }

    [Test]
    public void Prefab_HasMagnetModelPieces()
    {
        var prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
        Assert.IsNotNull(prefab, $"Missing prefab: {PrefabPath}");

        var renderers = prefab.GetComponentsInChildren<MeshRenderer>(true);
        Assert.AreEqual(1, renderers.Length, "magnet model should be a single mesh");
        Assert.AreEqual(1, renderers[0].sharedMaterials.Length, "one textured material");

        var material = renderers[0].sharedMaterials[0];
        Assert.IsNotNull(material, "magnet material missing");
        Assert.IsNotNull(material.GetTexture("_BaseMap"), "magnet albedo atlas not assigned");

        var filter = prefab.GetComponentInChildren<MeshFilter>(true);
        Assert.IsNotNull(filter, "MeshFilter missing");
        Assert.IsNotNull(filter.sharedMesh, "magnet mesh did not import");
        Assert.Greater(filter.sharedMesh.vertexCount, 100, "magnet mesh looks like a placeholder");
        Assert.GreaterOrEqual(filter.sharedMesh.subMeshCount, 1);

        Assert.IsNotNull(prefab.GetComponent<Collider>(), "pickup collider missing");
    }
}
#endif
