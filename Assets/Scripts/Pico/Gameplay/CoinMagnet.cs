using System;
using System.Collections.Generic;
using UnityEngine;

public class CoinMagnet : MonoBehaviour
{
    // 只吸普通金币（掉落的/生成的）；砖块类 CoinBrick / GoldBrick 不参与吸附
    private static readonly string[] CoinTags = { "Coin" };

    public float baseRadius = 0.4f;
    public float referenceTableSize = 1.5f;
    public float minRadiusScale = 0.5f;
    public float maxRadiusScale = 3f;
    public float scanInterval = 0.2f;
    public float flightSpeed = 1f;
    public float arcHeight = 0.25f;
    public GameObject activeEffectPrefab;
    public float activeEffectScale = 0.06f;

    private readonly List<GameObject> _coinBuffer = new List<GameObject>();
    private Transform _target;
    private GameObject _effectInstance;
    private float _remaining;
    private float _scanTimer;
    private float _radiusScale = 1f;

    public event Action<GameObject> CoinArrived;
    public event Action<bool> ActiveChanged;

    public bool IsActive => _remaining > 0f;
    public float RemainingTime => _remaining;
    public float RadiusScale => _radiusScale;
    public float CurrentRadius => baseRadius * _radiusScale;
    public Transform AttractTarget => _target != null ? _target : transform;

    public void SetTableArea(PicoFloorArea area)
    {
        var bounds = area.PlanarBounds;
        var size = Mathf.Min(bounds.size.x, bounds.size.z);
        if (size <= 0.001f)
        {
            return;
        }

        _radiusScale = Mathf.Clamp(size / Mathf.Max(0.01f, referenceTableSize), minRadiusScale,
            maxRadiusScale);
    }

    public void Activate(float duration, Transform target = null)
    {
        if (target != null)
        {
            _target = target;
        }

        var wasActive = IsActive;
        _remaining = Mathf.Max(_remaining, duration);
        _scanTimer = 0f;
        SetEffectVisible(true);
        if (!wasActive)
        {
            ActiveChanged?.Invoke(true);
        }
    }

    public void Deactivate()
    {
        var wasActive = IsActive;
        _remaining = 0f;
        SetEffectVisible(false);
        if (wasActive)
        {
            ActiveChanged?.Invoke(false);
        }
    }

    private void Update()
    {
        if (!IsActive)
        {
            return;
        }

        _remaining -= Time.deltaTime;
        if (_remaining <= 0f)
        {
            Deactivate();
            return;
        }

        _scanTimer -= Time.deltaTime;
        if (_scanTimer > 0f)
        {
            return;
        }

        _scanTimer = Mathf.Max(0.02f, scanInterval);
        AttractNearbyCoins();
    }

    public int AttractNearbyCoins()
    {
        CollectTaggedCoins();
        var center = AttractTarget.position;
        var radiusSqr = CurrentRadius * CurrentRadius;
        var attracted = 0;

        for (var i = 0; i < _coinBuffer.Count; i++)
        {
            var coin = _coinBuffer[i];
            if (coin == null || !coin.activeInHierarchy)
            {
                continue;
            }

            if (coin.GetComponent<CoinMagnetFlight>() != null)
            {
                continue;
            }

            var delta = coin.transform.position - center;
            delta.y = 0f;
            if (delta.sqrMagnitude > radiusSqr)
            {
                continue;
            }

            var distance = Vector3.Distance(coin.transform.position, center);
            var duration = distance / Mathf.Max(0.01f, flightSpeed);
            var flight = coin.AddComponent<CoinMagnetFlight>();
            flight.Launch(AttractTarget, duration, arcHeight, OnFlightArrived);
            attracted++;
        }

        _coinBuffer.Clear();
        return attracted;
    }

    private void CollectTaggedCoins()
    {
        _coinBuffer.Clear();
        for (var i = 0; i < CoinTags.Length; i++)
        {
            GameObject[] found;
            try
            {
                found = GameObject.FindGameObjectsWithTag(CoinTags[i]);
            }
            catch (UnityException)
            {
                continue;
            }

            for (var j = 0; j < found.Length; j++)
            {
                if (!_coinBuffer.Contains(found[j]))
                {
                    _coinBuffer.Add(found[j]);
                }
            }
        }
    }

    private void OnFlightArrived(CoinMagnetFlight flight)
    {
        if (flight == null)
        {
            return;
        }

        var coin = flight.gameObject;
        CoinArrived?.Invoke(coin);
        if (coin != null)
        {
            Destroy(coin);
        }
    }

    private void SetEffectVisible(bool visible)
    {
        if (activeEffectPrefab == null)
        {
            return;
        }

        if (_effectInstance == null)
        {
            _effectInstance = Instantiate(activeEffectPrefab, AttractTarget);
            _effectInstance.transform.localPosition = Vector3.zero;
            _effectInstance.transform.localRotation = Quaternion.identity;
            _effectInstance.transform.localScale =
                Vector3.one * Mathf.Max(0.0001f, activeEffectScale);
        }

        if (_effectInstance == null)
        {
            return;
        }

        _effectInstance.SetActive(visible);
    }

    private void OnDisable()
    {
        Deactivate();
    }
}
