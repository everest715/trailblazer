using System;
using UnityEngine;

public class CoinMagnetFlight : MonoBehaviour
{
    private Transform _target;
    private Action<CoinMagnetFlight> _arrived;
    private Collider[] _colliders;
    private Vector3 _start;
    private Vector3 _initialScale;
    private float _duration;
    private float _arcHeight;
    private float _elapsed;

    public bool IsFlying { get; private set; }

    public void Launch(Transform target, float duration, float arcHeight,
        Action<CoinMagnetFlight> arrived)
    {
        _target = target;
        _arrived = arrived;
        _arcHeight = Mathf.Max(0f, arcHeight);
        _duration = Mathf.Max(0.01f, duration);
        _elapsed = 0f;
        _start = transform.position;
        _initialScale = transform.localScale;

        _colliders = GetComponentsInChildren<Collider>(true);
        for (var i = 0; i < _colliders.Length; i++)
        {
            if (_colliders[i] != null)
            {
                _colliders[i].enabled = false;
            }
        }

        IsFlying = true;
    }

    private void Update()
    {
        if (!IsFlying)
        {
            return;
        }

        if (_target == null)
        {
            Cancel();
            return;
        }

        _elapsed += Time.deltaTime;
        var progress = Mathf.Clamp01(_elapsed / _duration);
        var eased = Mathf.SmoothStep(0f, 1f, progress);
        var end = _target.position;

        var control1 = _start + Vector3.up * _arcHeight;
        var control2 = end + Vector3.up * (_arcHeight * 0.35f);
        transform.position = EvaluateBezier(_start, control1, control2, end, eased);
        transform.localScale = Vector3.Lerp(_initialScale, _initialScale * 0.55f, eased);
        transform.Rotate(0f, 720f * Time.deltaTime, 0f, Space.World);

        if (progress < 1f)
        {
            return;
        }

        IsFlying = false;
        enabled = false;
        var arrived = _arrived;
        _arrived = null;
        arrived?.Invoke(this);
    }

    private void Cancel()
    {
        IsFlying = false;
        enabled = false;
        _arrived = null;
        transform.localScale = _initialScale;
        for (var i = 0; i < _colliders.Length; i++)
        {
            if (_colliders[i] != null)
            {
                _colliders[i].enabled = true;
            }
        }
    }

    private static Vector3 EvaluateBezier(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
    {
        var inverse = 1f - t;
        var weight0 = inverse * inverse * inverse;
        var weight1 = 3f * inverse * inverse * t;
        var weight2 = 3f * inverse * t * t;
        var weight3 = t * t * t;
        return p0 * weight0 + p1 * weight1 + p2 * weight2 + p3 * weight3;
    }
}
