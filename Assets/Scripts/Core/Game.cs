using System.Collections;
using System.Collections.Generic;
using System.Net.Mail;
using TMPro;
using Unity.Mathematics;
using Unity.VisualScripting;
using UnityEngine;
using UnityEngine.Rendering.UI;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

public class Game : MonoBehaviour
{
    public float startTimeout = 6f;
    public float startThreshold = 1.5f;
    public float trackScale = 1f;
    public float groundHeight;
    public float gateHeightOffset = 0.1f;
    
    public DrawTrail drawTrail;
    public float timer = 80f;
    public float multTimer = 7.5f;
    public int trailDelta = 5;
    public float timeDelta = 7.5f;

    public float magnetDuration = 6f;
    public float magnetRadius = 0.4f;
    public float magnetReferenceTableSize = 1.5f;
    public float magnetFlightSpeed = 1f;
    public float magnetArcHeight = 0.25f;
    public GameObject magnetActiveEffect;
    public float magnetEffectScale = 0.06f;
    public AudioClip magnetSound;

    public GameObject gameScripts;
    public TextMeshProUGUI scoreText;
    public TextMeshProUGUI timerText;
    public GameObject showMultiplier;

    public int score = 0;
    
    public AudioClip startSound1;
    public AudioClip startSound2;
    
    
    public AudioClip multEndSound;
    public AudioClip errorSound;
    // public AudioClip boostSound;

    public GameObject gate1;
    public GameObject gate2;
    public GameObject gate3;
    public GameObject gate4;
    public GameObject flag;

    public GameObject cap;
    public Material capGoldMaterial;
    public int goldCapScoreThreshold = 10;

    public GameObject activeGate;
    public GameObject blockedGate;
    public GameObject finalGate;
    
    public VignetteController vignette;

    public GameObject tryAgainText;
    public GameObject playAgainText;
    public GameObject startingArea;

    private int _mult = 1;
    private bool _gameStarted = false;
    private int _checkpoints = 0;
    private bool _capTurnedGold;

    private float _startTime;
    private AudioSource _audioSource;
    private PicoSceneCaptureFloorAreaProvider _surfaceProvider;
    
    private readonly Color _defaultColor = new Color(0f, 0.7f, 0.7f);
    private readonly Color _coinColor = new Color(0.9f, 0.9f, 0.4f);
    private readonly Color _3CoinColor = new Color(0.9f, 0.6f, 0.3f);
    private readonly Color _timeBonusColor = new Color(0.2f, 0.4f, 0.9f);
    private readonly Color _multiplierColor = new Color(0.4f, 0.9f, 0.4f);
    private readonly Color _bombColor = new Color(0.9f, 0.1f, 0.1f);
    private readonly Color _magnetColor = new Color(0.95f, 0.75f, 0.2f);
    private const float VignetteIntensity = 0.4f;

    private CoinMagnet _coinMagnet;

    private void Awake()
    {
        _coinMagnet = GetComponent<CoinMagnet>();
        if (_coinMagnet == null)
        {
            _coinMagnet = gameObject.AddComponent<CoinMagnet>();
        }

        _coinMagnet.baseRadius = magnetRadius;
        _coinMagnet.referenceTableSize = magnetReferenceTableSize;
        _coinMagnet.flightSpeed = magnetFlightSpeed;
        _coinMagnet.arcHeight = magnetArcHeight;
        _coinMagnet.activeEffectPrefab = magnetActiveEffect;
        _coinMagnet.activeEffectScale = magnetEffectScale;
        _coinMagnet.CoinArrived += OnCoinArrived;
    }

    private async void Start()
    {
        _audioSource = GetComponent<AudioSource>();
        await AlignGatesToGround();
    }

    private static Vector3 HeadsetPosition()
    {
        var camera = Camera.main;
        return camera != null ? camera.transform.position : Vector3.zero;
    }

    // Derives the table frame from the detected surface quad itself. The anchor rotation that
    // comes back from scene capture is not guaranteed to follow the table's long side, so the
    // longest edge is used instead.
    private static bool TryGetSurfaceFrame(PicoFloorArea area, out Vector3 center, out Vector3 longAxis,
        out float halfLong, out float halfShort)
    {
        center = Vector3.zero;
        longAxis = Vector3.forward;
        halfLong = 0f;
        halfShort = 0f;
        var vertices = area.Vertices;
        if (vertices == null || vertices.Length < 3)
        {
            return false;
        }

        var longestEdge = Vector3.zero;
        var longestLength = 0f;
        var sum = Vector3.zero;
        for (var i = 0; i < vertices.Length; i++)
        {
            sum += vertices[i];
            var edge = vertices[(i + 1) % vertices.Length] - vertices[i];
            edge.y = 0f;
            if (edge.magnitude > longestLength)
            {
                longestLength = edge.magnitude;
                longestEdge = edge;
            }
        }

        if (longestLength < 0.001f)
        {
            return false;
        }

        longAxis = longestEdge / longestLength;
        var shortAxis = Vector3.Cross(Vector3.up, longAxis);
        center = sum / vertices.Length;

        var minAlong = float.MaxValue;
        var maxAlong = float.MinValue;
        var minShort = float.MaxValue;
        var maxShort = float.MinValue;
        foreach (var vertex in vertices)
        {
            var offset = vertex - center;
            offset.y = 0f;
            var along = Vector3.Dot(offset, longAxis);
            var across = Vector3.Dot(offset, shortAxis);
            minAlong = Mathf.Min(minAlong, along);
            maxAlong = Mathf.Max(maxAlong, along);
            minShort = Mathf.Min(minShort, across);
            maxShort = Mathf.Max(maxShort, across);
        }

        halfLong = (maxAlong - minAlong) * 0.5f;
        halfShort = (maxShort - minShort) * 0.5f;
        center += longAxis * ((maxAlong + minAlong) * 0.5f) + shortAxis * ((maxShort + minShort) * 0.5f);
        center.y = area.SurfaceHeight;
        return halfLong > 0.001f && halfShort > 0.001f;
    }

    private async System.Threading.Tasks.Task AlignGatesToGround()
    {
        var alignedToArea = false;
        var providers = Resources.FindObjectsOfTypeAll<PicoSceneCaptureFloorAreaProvider>();
        var provider = providers.Length > 0 ? providers[0] : null;
        if (provider != null)
        {
            _surfaceProvider = provider;
            _surfaceProvider.AreasUpdated += OnSurfaceAreasUpdated;
            try
            {
                var areas = await provider.GetFloorAreasAsync();
                if (areas.Count > 0)
                {
                    AlignGatesToArea(areas[0]);
                    alignedToArea = true;
                }
            }
            catch (System.Exception)
            {
                // keep the fallback height when scene capture is unavailable
            }
        }

        foreach (var gate in new[] { gate1, gate2, gate3, gate4 })
        {
            if (gate != null)
            {
                gate.transform.position = new Vector3(gate.transform.position.x, groundHeight, gate.transform.position.z);
            }
        }

        if (!alignedToArea && flag != null)
        {
            flag.transform.position = new Vector3(flag.transform.position.x, groundHeight, flag.transform.position.z);
        }
    }
    
    private void AlignGatesToArea(PicoFloorArea area)
    {
        if (_coinMagnet != null)
        {
            _coinMagnet.SetTableArea(area);
        }

        var gates = new[] { gate1, gate2, gate3, gate4 };
        if (area.Vertices == null || area.Vertices.Length < 3 ||
            gate1 == null || gate2 == null || gate3 == null || gate4 == null)
        {
            return;
        }

        groundHeight = area.SurfaceHeight + gateHeightOffset;
        if (!TryGetSurfaceFrame(area, out var surfaceCenter, out var surfaceLongAxis,
                out var halfLong, out var halfShort))
        {
            return;
        }

        var target = surfaceCenter;
        target.y = groundHeight;
        if (!area.ContainsXZ(target) && !area.TryGetRandomPoint(out target))
        {
            return;
        }
        target.y = groundHeight;

        var formation = new List<GameObject>(gates);
        if (flag != null)
        {
            formation.Add(flag);
        }

        var gatesRoot = gate1.transform.parent;
        var rootScale = gatesRoot != null ? gatesRoot.lossyScale : Vector3.one;

        var designPositions = new Vector3[formation.Count];
        var designBounds = new Bounds(Vector3.zero, Vector3.zero);
        for (var i = 0; i < formation.Count; i++)
        {
            var design = gatesRoot != null
                ? gatesRoot.InverseTransformPoint(formation[i].transform.position)
                : formation[i].transform.position;
            designPositions[i] = new Vector3(design.x, 0f, design.z);
            if (i == 0)
            {
                designBounds = new Bounds(designPositions[0], Vector3.zero);
            }
            else
            {
                designBounds.Encapsulate(designPositions[i]);
            }
        }

        var designLongAxis = designBounds.size.z >= designBounds.size.x ? Vector3.forward : Vector3.right;
        var toHeadset = HeadsetPosition() - surfaceCenter;
        toHeadset.y = 0f;
        var trackAxis = Vector3.Dot(toHeadset, surfaceLongAxis) > 0f ? -surfaceLongAxis : surfaceLongAxis;
        var alignmentRotation = Quaternion.LookRotation(trackAxis, Vector3.up)
            * Quaternion.FromToRotation(designLongAxis, Vector3.forward);
        var trackShortAxis = Vector3.Cross(Vector3.up, trackAxis);

        var offsets = new Vector3[formation.Count];
        var minAlong = float.MaxValue;
        var maxAlong = float.MinValue;
        var minShort = float.MaxValue;
        var maxShort = float.MinValue;
        for (var i = 0; i < formation.Count; i++)
        {
            var designOffset = designPositions[i] - designBounds.center;
            designOffset.y = 0f;
            offsets[i] = alignmentRotation * Vector3.Scale(designOffset, rootScale);
            var along = Vector3.Dot(offsets[i], trackAxis);
            var across = Vector3.Dot(offsets[i], trackShortAxis);
            minAlong = Mathf.Min(minAlong, along);
            maxAlong = Mathf.Max(maxAlong, along);
            minShort = Mathf.Min(minShort, across);
            maxShort = Mathf.Max(maxShort, across);
        }

        var scale = 1f;
        var alongSpan = maxAlong - minAlong;
        var shortSpan = maxShort - minShort;
        if (alongSpan > 0.001f)
        {
            scale = Mathf.Min(scale, halfLong * 2f * 0.9f / alongSpan);
        }
        if (shortSpan > 0.001f)
        {
            scale = Mathf.Min(scale, halfShort * 2f * 0.9f / shortSpan);
        }

        var recenter = trackAxis * ((maxAlong + minAlong) * 0.5f)
            + trackShortAxis * ((maxShort + minShort) * 0.5f);
        var fitted = new Vector3[formation.Count];
        for (var attempt = 0; attempt < 20; attempt++)
        {
            for (var i = 0; i < formation.Count; i++)
            {
                fitted[i] = target + (offsets[i] - recenter) * scale;
                fitted[i].y = groundHeight;
            }

            if (AllPointsInside(fitted, area))
            {
                break;
            }
            scale *= 0.9f;
        }

        if (!AllPointsInside(fitted, area))
        {
            for (var i = 0; i < fitted.Length; i++)
            {
                fitted[i] = target;
            }
        }

        if (gatesRoot != null)
        {
            gatesRoot.rotation = alignmentRotation;
            gatesRoot.position = new Vector3(target.x, gatesRoot.position.y, target.z);
        }
        for (var i = 0; i < gates.Length; i++)
        {
            gates[i].transform.position = fitted[i];
        }

        if (flag != null)
        {
            var flagPosition = fitted[fitted.Length - 1];
            flagPosition.y = area.SurfaceHeight;
            flag.transform.position = flagPosition;
        }
    }

    private static bool AllPointsInside(Vector3[] points, PicoFloorArea area)
    {
        foreach (var point in points)
        {
            if (!area.ContainsXZ(point))
            {
                return false;
            }
        }
        return true;
    }

    private void OnSurfaceAreasUpdated(IReadOnlyList<PicoFloorArea> areas)
    {
        // Moving the track after the run has started would teleport gates under the player.
        if (_gameStarted)
        {
            return;
        }

        if (areas.Count > 0)
        {
            AlignGatesToArea(areas[0]);
        }
    }

    private void OnDestroy()
    {
        if (_surfaceProvider != null)
        {
            _surfaceProvider.AreasUpdated -= OnSurfaceAreasUpdated;
        }

        if (_coinMagnet != null)
        {
            _coinMagnet.CoinArrived -= OnCoinArrived;
        }
    }

    private void OnCoinArrived(GameObject coin)
    {
        if (coin == null)
        {
            return;
        }

        StartCoroutine(SetVignette(_coinColor));
        UpdateScore(1);
    }

    private void StartGame()
    {
        if (_gameStarted) return;
        _gameStarted = true;
        gameScripts.SetActive(true);
        var powerUpSpawner = gameScripts.GetComponentInChildren<SpawnPowerUps>(true);
        if (powerUpSpawner != null)
        {
            powerUpSpawner.gameObject.SetActive(true);
            powerUpSpawner.SpawnNow();
        }
        var enemySpawner = gameScripts.GetComponentInChildren<SpawnEnemies>(true);
        if (enemySpawner != null)
        {
            enemySpawner.gameObject.SetActive(true);
            enemySpawner.SpawnNow();
        }
        StartCoroutine(Timer());
    }
    
    private void OnTriggerEnter(Collider other)
    {
        if (other.CompareTag("Gate"))
        {
            StartCoroutine(SetVignette(_defaultColor));
            StartCoroutine(HandleCheckpoint(other));
        }
        else if (other.CompareTag("DenyGate"))
        {
            _audioSource.PlayOneShot(errorSound);
            other.gameObject.SetActive(false);
        }
        else if (other.CompareTag("StartingArea"))
        {
            SceneManager.LoadScene(SceneManager.GetActiveScene().buildIndex);
        }
        else if (other.CompareTag("Coin"))
        {
            StartCoroutine(SetVignette(_coinColor));
            
            Destroy(other.gameObject);
            UpdateScore(1*_mult);
        } 
        else if (other.CompareTag("CoinBrick"))
        {
            StartCoroutine(SetVignette(_coinColor));
            
            Destroy(other.gameObject);
            UpdateScore(1*_mult);
        } 
        else if (other.CompareTag("GoldBrick"))
        {
            StartCoroutine(SetVignette(_3CoinColor));
            
            UpdateScore(3*_mult);
            Destroy(other.gameObject);
        } 
        else if (other.CompareTag("TimeBonus"))
        {
            StartCoroutine(SetVignette(_timeBonusColor));
            
            Destroy(other.gameObject);
            timer += timeDelta;
        } 
        // todo make boost work for multiplayer
        // else if (other.CompareTag("Boost"))
        // {
        //     
        //     Destroy(other.gameObject);
        //     GetComponent<AudioSource>().PlayOneShot(boostSound);
        // } 
        else if (other.CompareTag("Multiplier"))
        {
            Destroy(other.gameObject);
            StartCoroutine(Multiplier());
        }
        else if (other.CompareTag("Magnet"))
        {
            StartCoroutine(SetVignette(_magnetColor));

            Destroy(other.gameObject);
            if (magnetSound != null)
            {
                _audioSource.PlayOneShot(magnetSound);
            }
            _coinMagnet.Activate(magnetDuration, transform);
        }
        else if (other.CompareTag("Bomb"))
        {
            StartCoroutine(SetVignette(_bombColor));
            
            Destroy(other.gameObject);
            UpdateScore(-1*_mult);
        } 
    }
    private void UpdateScore(int change)
    {
        score += change * _mult;
        scoreText.text = "" + score;
        for (int i = 0; i < change; i++)
        {
            drawTrail.segmentTotal += trailDelta;
        }

        if (!_capTurnedGold && score >= goldCapScoreThreshold)
        {
            TurnCapGold();
        }
    }

    private void TurnCapGold()
    {
        if (cap == null)
        {
            cap = GameObject.Find("Cap");
        }
        if (cap == null)
        {
            return;
        }

        _capTurnedGold = true;
        var goldMaterial = capGoldMaterial != null ? capGoldMaterial : CreateGoldMaterial();
        foreach (var childRenderer in cap.GetComponentsInChildren<Renderer>(true))
        {
            var materials = childRenderer.sharedMaterials;
            for (var i = 0; i < materials.Length; i++)
            {
                materials[i] = goldMaterial;
            }
            childRenderer.sharedMaterials = materials;
        }
    }

    private static Material CreateGoldMaterial()
    {
        var material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
        material.SetColor("_BaseColor", new Color(1f, 0.78f, 0.2f));
        material.SetFloat("_Metallic", 1f);
        material.SetFloat("_Smoothness", 0.85f);
        return material;
    }

    private IEnumerator Timer()
    {
        while (timer > 0)
        {
            timer -= 1;
            timerText.text = "" + timer;
            yield return new WaitForSeconds(1f);
        }
        if (_coinMagnet != null)
        {
            _coinMagnet.Deactivate();
        }

        gameScripts.SetActive(false);
        playAgainText.SetActive(true);
        startingArea.SetActive(true);
        
        drawTrail.vignette.SetIntensity(0f, 0.4f);
    }

    private IEnumerator Multiplier()
    {
        _mult = 2;
        showMultiplier.SetActive(true);
        for (int i = 1; i < multTimer; i++)
        {
            StartCoroutine(SetVignette(_multiplierColor));
            yield return new WaitForSeconds(1f);
        }
        yield return new WaitForSeconds(multTimer - math.floor(multTimer));
        _audioSource.PlayOneShot(multEndSound);
        showMultiplier.SetActive(false);
        _mult = 1;
    }
    
    private IEnumerator HandleCheckpoint(Collider gate)
    {
        switch (_checkpoints)
        {
            case 0:
                _startTime = Time.time;
                gate1.GetComponentInChildren<ParticleSystem>()?.Play();
                gate.gameObject.SetActive(false);
                yield return new WaitForSeconds(0.01f);
                gate2 = EnableGate(gate2);
                break;

            case 1:
                gate2.GetComponentInChildren<ParticleSystem>()?.Play();
                gate.gameObject.SetActive(false);
                yield return new WaitForSeconds(0.01f);
                gate3 = EnableGate(gate3);
                break;

            case 2:
                gate3.GetComponentInChildren<ParticleSystem>()?.Play();
                gate.gameObject.SetActive(false);
                yield return new WaitForSeconds(0.01f);

                var elapsedTime = Time.time - _startTime;
                if (elapsedTime < startThreshold || elapsedTime > startTimeout)
                {
                    tryAgainText.SetActive(true);
                    startingArea.SetActive(true);
                    gate4 = EnableGate(gate4, speedFault: true);
                }
                else
                {
                    gate4 = EnableGate(gate4, final: true);
                }
                break;

            case 3:
                gate4.GetComponentInChildren<ParticleSystem>()?.Play();
                _audioSource.PlayOneShot(startSound2);
                gate.gameObject.SetActive(false);
                yield return new WaitForSeconds(0.01f);
                StartGame();
                break;
        }
    }

    private GameObject EnableGate(GameObject g, bool final = false, bool speedFault = false)
    {
        _audioSource.PlayOneShot(startSound1);
        _checkpoints++;
        
        var position = g.transform.position;
        position.y = groundHeight;
        var rotation = g.transform.rotation;
        var scale = g.transform.lossyScale;
        Destroy(g);

        var gate = Instantiate(final ? finalGate : speedFault ? blockedGate : activeGate, position, rotation);
        gate.transform.localScale = scale;
        return gate;
    }

    public IEnumerator SetVignette(Color color, float intensity = VignetteIntensity)
    {
        vignette.SetColor(color, 0.25f);
        vignette.SetIntensity(intensity, 0.25f);
        yield return new WaitForSeconds(0.5f);
        vignette.SetIntensity(0, 0.5f);
    }
}
