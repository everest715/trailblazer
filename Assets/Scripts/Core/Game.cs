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
    public float magnetFlightDuration = 0.45f;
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
        _coinMagnet.flightDuration = magnetFlightDuration;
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

    private void AlignGatesToHeadset()
    {
        if (gate1 == null || gate1.transform.parent == null || Camera.main == null)
        {
            return;
        }

        var headset = Camera.main.transform;
        var forward = headset.forward;
        forward.y = 0f;
        if (forward.sqrMagnitude < 0.001f)
        {
            return;
        }

        forward.Normalize();
        var gatesRoot = gate1.transform.parent;
        var distance = new Vector2(gatesRoot.localPosition.x, gatesRoot.localPosition.z).magnitude;
        if (distance < 0.01f)
        {
            distance = 1.5f;
        }

        var position = headset.position + forward * distance;
        position.y = gatesRoot.position.y;
        gatesRoot.SetPositionAndRotation(position, Quaternion.LookRotation(forward, Vector3.up));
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
        var target = area.PlanarBounds.center;
        target.y = groundHeight;
        if (!area.ContainsXZ(target))
        {
            if (!area.TryGetRandomPoint(out target))
            {
                return;
            }
        }

        var formation = new List<GameObject>(gates);
        if (flag != null)
        {
            formation.Add(flag);
        }

        var currentBounds = new Bounds(formation[0].transform.position, Vector3.zero);
        foreach (var item in formation)
        {
            currentBounds.Encapsulate(item.transform.position);
        }

        var scale = 1f;
        if (currentBounds.size.x > 0.001f)
        {
            scale = Mathf.Min(scale, area.PlanarBounds.size.x * 0.9f / currentBounds.size.x);
        }
        if (currentBounds.size.z > 0.001f)
        {
            scale = Mathf.Min(scale, area.PlanarBounds.size.z * 0.9f / currentBounds.size.z);
        }

        var fitted = new Vector3[formation.Count];
        for (var attempt = 0; attempt < 20; attempt++)
        {
            for (var i = 0; i < formation.Count; i++)
            {
                var offset = formation[i].transform.position - currentBounds.center;
                fitted[i] = target + offset * scale;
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

        var gatesRoot = gate1.transform.parent;
        if (gatesRoot != null)
        {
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
