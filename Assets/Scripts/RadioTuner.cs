using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;
using Minis;
using UnityEngine.Serialization;

[RequireComponent(typeof(AudioSource))]
public class RadioTuner : MonoBehaviour
{
    [Header("Integracja z MidiRandomButtonGame")]
    [Tooltip("Jeśli zaznaczone, radio nie uruchomi się samo w Start() – poczeka na wywołanie StartRadio().")]
    public bool waitForExternalStart = true;

    [Tooltip("Jeśli zaznaczone, po złapaniu stacji radio czeka na wciśnięcie przycisku MIDI zamiast samo przeskakiwać do kolejnej stacji.")]
    public bool waitForExternalAdvance = true;

    public UnityEvent onStationLocked;

    [Header("MIDI – pokrętła")]
    [Tooltip("Numer CC pokrętła częstotliwości. -1 = tryb nauki (pierwsze ruszone pokrętło).")]
    public int frequencyCC = -1;

    [Tooltip("Numer CC pokrętła przesteru. -1 = tryb nauki (drugie, inne ruszone pokrętło).")]
    [FormerlySerializedAs("antennaCC")]
    public int distortionCC = -1;

    [Tooltip("Zaznacz, jeśli pokrętła są nieskończone (enkodery) i wysyłają wartości względne (1..63 = w prawo, 65..127 = w lewo).")]
    public bool relativeEncoders = false;

    [Tooltip("Ile zmienia się pozycja za jeden 'klik' enkodera (tylko tryb względny).")]
    public float relativeStep = 0.004f;

    [Tooltip("Pad (dowolna nuta) = pomiń stację i wylosuj nową. Wyłączone domyślnie, żeby nie kolidować z grą na padach 1-8.")]
    public bool padSkipsStation = false;

    [Header("Klawiatura (test bez MIDI)")]
    [Tooltip("Zmiana pozycji pokrętła na sekundę przy trzymaniu strzałki.")]
    public float keyboardSpeed = 0.12f;

    [Header("Rozgrywka")]
    [Tooltip("Z jakiej odległości (0..1) na pokrętle częstotliwości zaczyna być słychać stację.")]
    public float frequencyWidth = 0.15f;

    [Tooltip("Z jakiej odległości (0..1) od celu przester zaczyna słabnąć.")]
    [FormerlySerializedAs("antennaWidth")]
    public float distortionWidth = 0.4f;

    [Tooltip("Tolerancja trafienia na poziomie 1 (dla przesteru ×2).")]
    public float lockTolerance = 0.035f;

    [Tooltip("Najmniejsza tolerancja (uwaga: MIDI ma tylko 128 kroków ≈ 0.008).")]
    public float minLockTolerance = 0.015f;

    [Tooltip("Mnożnik tolerancji po każdym poziomie.")]
    public float toleranceShrinkPerLevel = 0.85f;

    [Tooltip("Ile sekund trzeba utrzymać dostrojenie.")]
    public float lockHoldTime = 1.5f;

    [Tooltip("Ile sekund słuchamy złapanej stacji przed kolejną (tylko gdy Wait For External Advance = false).")]
    public float celebrateTime = 4f;

    [Header("Dźwięk")]
    [Range(0f, 1f)] public float masterVolume = 0.6f;

    [Tooltip("Opcjonalnie: własne nagrania stacji. Puste = proceduralne melodyjki.")]
    public AudioClip[] stationClips;

    [Header("Debug (tylko konsola edytora)")]
    [Tooltip("Wypisuj pozycję celu w konsoli przy każdej nowej stacji.")]
    public bool logTarget = false;

    // ---------- stan gry (wątek główny) ----------
    float _knobA = 0.5f, _knobB = 0.5f;
    float _prevKnobA = 0.5f, _prevKnobB = 0.5f;
    float _targetA, _targetB;
    float _holdTimer;
    int _level = 1;
    bool _celebrating;
    bool _stationLocked;
    bool _warnedNoKeyboard;
    bool _isActive;
    bool _hasPreparedStation;
    AudioSource _source;
    readonly HashSet<MidiDevice> _devices = new HashSet<MidiDevice>();

    // ---------- parametry przekazywane do wątku audio ----------
    volatile float _tStation, _tNoise, _tDist = 1f, _tWhistleAmp, _tWhistleFreq = 1000f, _tNoiseColor = 0.3f, _tMove;
    volatile bool _chimeTrigger, _useClip, _resetSynth;
    volatile Station _station;

    // ---------- stan wątku audio ----------
    int _sampleRate;
    float _sStation, _sNoise, _sDist = 1f, _sWhistleAmp, _sWhistleFreq = 1000f, _sNoiseColor = 0.3f, _sMove;
    float _lp1, _lp2, _hp, _noiseLp, _crackle, _heldSample;
    int _holdCounter;
    float _whistlePhase, _melPhase, _bassPhase;
    long _synthSample;
    float _chimeT = 10f;
    System.Random _rng = new System.Random();

    public bool IsStationLocked => _stationLocked;

    class Station
    {
        public float[] noteFreq;   // 0 = pauza
        public float[] bassFreq;
        public float bpm, decay;
        public int wave;           // 0 sinus, 1 trójkąt, 2 miękki prostokąt
    }

    // =====================================================================
    // Cykl życia
    // =====================================================================

    void Awake()
    {
        _sampleRate = AudioSettings.outputSampleRate;
        _source = GetComponent<AudioSource>();
        _source.playOnAwake = false;
        _source.spatialBlend = 0f;
        _source.loop = true;
    }

    void Start()
    {
        if (!waitForExternalStart)
            StartRadio();
    }

    void OnEnable()
    {
        InputSystem.onDeviceChange += OnDeviceChange;
        foreach (var d in InputSystem.devices)
            if (d is MidiDevice m) Register(m);

        if (_devices.Count == 0)
            Debug.LogWarning("[Radio] Brak urządzenia MIDI – sterowanie strzałkami.");
    }

    void OnDisable()
    {
        InputSystem.onDeviceChange -= OnDeviceChange;
        foreach (var m in _devices) Unregister(m);
        _devices.Clear();
    }

    // =====================================================================
    // Sterowanie z zewnątrz (Start / Pauza / Nowa runda)
    // =====================================================================

    public void PrepareNewStation(bool advanceLevel)
    {
        StopRadio();

        if (advanceLevel)
            _level++;

        _stationLocked = false;
        _celebrating = false;
        _holdTimer = 0f;
        _hasPreparedStation = true;

        _targetA = RandomAwayFrom(_knobA, 0.3f);
        _targetB = RandomAwayFrom(_knobB, 0.2f);
        if (logTarget) Debug.Log($"[Radio] Poziom {_level} | Cel: częstotliwość {_targetA:F3}, przester {_targetB:F3}");

        if (stationClips != null && stationClips.Length > 0)
        {
            _useClip = true;
            _source.clip = stationClips[Random.Range(0, stationClips.Length)];
            _source.time = Random.Range(0f, _source.clip.length * 0.5f);
        }
        else
        {
            _useClip = false;
            _source.clip = null;
            _station = GenerateStation();
            _resetSynth = true;
        }
    }

    public void StartRadio()
    {
        _isActive = true;

        if (!_hasPreparedStation)
            PrepareNewStation(false);

        if (_source != null && !_source.isPlaying)
            _source.Play();
    }

    public void PauseRadio()
    {
        _isActive = false;

        if (_source != null && _source.isPlaying)
        {
            if (_useClip) _source.Pause();
            else _source.Stop();
        }
    }

    public void ResumeRadio()
    {
        _isActive = true;

        if (!_hasPreparedStation)
        {
            StartRadio();
            return;
        }

        if (_source != null && !_source.isPlaying)
        {
            if (_useClip) _source.UnPause();
            else _source.Play();
        }
    }

    public void StopRadio()
    {
        _isActive = false;
        _celebrating = false;
        StopAllCoroutines();

        if (_source != null && _source.isPlaying)
            _source.Stop();
    }

    // =====================================================================
    // MIDI
    // =====================================================================

    void OnDeviceChange(InputDevice device, InputDeviceChange change)
    {
        if (device is not MidiDevice m) return;
        if (change == InputDeviceChange.Added) Register(m);
        else if (change == InputDeviceChange.Removed) { Unregister(m); _devices.Remove(m); }
    }

    void Register(MidiDevice m)
    {
        if (!_devices.Add(m)) return;
        m.onWillControlChange += OnControlChange;
        m.onWillNoteOn += OnNoteOn;
        Debug.Log($"[Radio] MIDI: {m.displayName} (kanał {m.channel})");
    }

    void Unregister(MidiDevice m)
    {
        if (m == null) return;
        m.onWillControlChange -= OnControlChange;
        m.onWillNoteOn -= OnNoteOn;
    }

    void OnControlChange(MidiValueControl cc, float value)
    {
        if (!_isActive) return;

        int n = cc.controlNumber;

        if (frequencyCC < 0)
        {
            frequencyCC = n;
            Debug.Log($"[Radio] Pokrętło CZĘSTOTLIWOŚCI = CC {n}. Teraz rusz drugie pokrętło (przester).");
        }
        else if (distortionCC < 0 && n != frequencyCC)
        {
            distortionCC = n;
            Debug.Log($"[Radio] Pokrętło PRZESTERU = CC {n}.");
        }

        if (n == frequencyCC) _knobA = ApplyKnob(_knobA, value);
        else if (n == distortionCC) _knobB = ApplyKnob(_knobB, value);
    }

    float ApplyKnob(float current, float value)
    {
        if (!relativeEncoders) return Mathf.Clamp01(value);

        int raw = Mathf.RoundToInt(value * 127f);
        int delta = raw < 64 ? raw : raw - 128;
        return Mathf.Clamp01(current + delta * relativeStep);
    }

    void OnNoteOn(MidiNoteControl note, float velocity)
    {
        if (!_isActive) return;

        if (padSkipsStation && !_celebrating)
        {
            Debug.Log("[Radio] Pominięto stację.");
            NewStation();
        }
    }

    // =====================================================================
    // Logika gry
    // =====================================================================

    void Update()
    {
        if (!_isActive) return;

        HandleKeyboard();

        float dA = _stationLocked ? 0f : Mathf.Abs(_knobA - _targetA);
        float dB = _stationLocked ? 0f : Mathf.Abs(_knobB - _targetB);

        float presence = SmoothStep01(1f - dA / frequencyWidth);
        float clarity = SmoothStep01(1f - dB / distortionWidth);
        float quality = presence * clarity;

        float bleed = SmoothStep01(1f - dA / (frequencyWidth * 2.5f));
        _tStation = Mathf.Max(presence * Mathf.Lerp(0.35f, 1f, clarity), bleed * 0.12f);

        _tNoise = Mathf.Lerp(0.9f, 0.04f, Mathf.Lerp(presence * 0.6f, 1f, quality));
        _tNoiseColor = Mathf.Lerp(0.06f, 0.7f, Mathf.Clamp01(dA / 0.5f));

        float dt = Mathf.Max(Time.deltaTime, 0.0001f);
        float knobSpeed = (Mathf.Abs(_knobA - _prevKnobA) + Mathf.Abs(_knobB - _prevKnobB)) / dt;
        _prevKnobA = _knobA;
        _prevKnobB = _knobB;
        _tMove = _stationLocked ? 0f : Mathf.Clamp01(knobSpeed * 6f);

        _tDist = 1f - clarity;

        float tol = CurrentTolerance();
        bool inBand = dA < frequencyWidth;
        _tWhistleFreq = Mathf.Lerp(60f, 2500f, Mathf.Clamp01(dA / frequencyWidth));
        _tWhistleAmp = inBand && dA > tol ? 0.06f * presence * (1f - presence) * 4f : 0f;

        if (!_celebrating && !_stationLocked)
        {
            if (dA < tol && dB < tol * 2f)
            {
                _holdTimer += Time.deltaTime;
                if (_holdTimer >= lockHoldTime)
                    LockStation();
            }
            else
            {
                _holdTimer = Mathf.Max(0f, _holdTimer - Time.deltaTime * 2f);
            }
        }
    }

    void LockStation()
    {
        _stationLocked = true;
        _celebrating = true;
        _chimeTrigger = true;
        Debug.Log($"[Radio] Złapano stację! Poziom {_level} dostrojony – przyciski MIDI odblokowane.");
        onStationLocked?.Invoke();

        if (!waitForExternalAdvance)
            StartCoroutine(AutoAdvanceRoutine());
    }

    IEnumerator AutoAdvanceRoutine()
    {
        yield return new WaitForSeconds(celebrateTime);
        PrepareNewStation(true);
        StartRadio();
    }

    void HandleKeyboard()
    {
        var kb = Keyboard.current;
        if (kb == null)
        {
            if (!_warnedNoKeyboard) Debug.LogWarning("[Radio] Input System nie widzi klawiatury (Keyboard.current == null).");
            _warnedNoKeyboard = true;
            return;
        }

        float step = keyboardSpeed * Time.deltaTime;
        if (kb.shiftKey.isPressed) step *= 0.2f;

        if (kb.rightArrowKey.isPressed) _knobA = Mathf.Clamp01(_knobA + step);
        if (kb.leftArrowKey.isPressed) _knobA = Mathf.Clamp01(_knobA - step);
        if (kb.upArrowKey.isPressed) _knobB = Mathf.Clamp01(_knobB + step);
        if (kb.downArrowKey.isPressed) _knobB = Mathf.Clamp01(_knobB - step);

        if (kb.leftArrowKey.wasReleasedThisFrame || kb.rightArrowKey.wasReleasedThisFrame)
            Debug.Log($"[Radio] Częstotliwość: {_knobA:F3}");
        if (kb.upArrowKey.wasReleasedThisFrame || kb.downArrowKey.wasReleasedThisFrame)
            Debug.Log($"[Radio] Przester: {_knobB:F3}");

        if (!_celebrating && (kb.spaceKey.wasPressedThisFrame || kb.nKey.wasPressedThisFrame))
            NewStation();
    }

    float CurrentTolerance()
    {
        return Mathf.Max(minLockTolerance, lockTolerance * Mathf.Pow(toleranceShrinkPerLevel, _level - 1));
    }

    public void NewStation()
    {
        PrepareNewStation(false);
        StartRadio();
    }

    static float RandomAwayFrom(float current, float minDistance)
    {
        float t = 0.5f;
        for (int i = 0; i < 30; i++)
        {
            t = Random.Range(0.05f, 0.95f);
            if (Mathf.Abs(t - current) >= minDistance) break;
        }
        return t;
    }

    static float SmoothStep01(float x)
    {
        x = Mathf.Clamp01(x);
        return x * x * (3f - 2f * x);
    }

    static Station GenerateStation()
    {
        int[] scale = { 0, 2, 4, 7, 9, 12, 14, 16 };
        float[] roots = { 110f, 123.47f, 130.81f, 146.83f, 164.81f };
        int[] bassDegrees = { 0, 5, 7, 9, -3, -5 };

        float root = roots[Random.Range(0, roots.Length)];
        int len = Random.value < 0.5f ? 8 : 16;

        var st = new Station
        {
            noteFreq = new float[len],
            bassFreq = new float[4],
            bpm = Random.Range(90f, 150f),
            decay = Random.Range(3f, 9f),
            wave = Random.Range(0, 3),
        };

        for (int i = 0; i < len; i++)
            st.noteFreq[i] = Random.value < 0.2f ? 0f : root * 2f * Mathf.Pow(2f, scale[Random.Range(0, scale.Length)] / 12f);

        st.bassFreq[0] = root * 0.5f;
        for (int i = 1; i < 4; i++)
            st.bassFreq[i] = root * 0.5f * Mathf.Pow(2f, bassDegrees[Random.Range(0, bassDegrees.Length)] / 12f);

        return st;
    }

    // =====================================================================
    // Audio (wątek audio!)
    // =====================================================================

    void OnAudioFilterRead(float[] data, int channels)
    {
        if (_sampleRate == 0) return;

        float sr = _sampleRate;
        const float smooth = 0.0015f;
        float hpCoef = 1f - Mathf.Exp(-2f * Mathf.PI * 250f / sr);
        float lpCoef = 1f - Mathf.Exp(-2f * Mathf.PI * 6000f / sr);
        float crackleProb = 6f / sr;

        var st = _station;
        bool useClip = _useClip;
        if (_resetSynth) { _resetSynth = false; _synthSample = 0; }

        for (int i = 0; i < data.Length; i += channels)
        {
            _sStation += (_tStation - _sStation) * smooth;
            _sNoise += (_tNoise - _sNoise) * smooth;
            _sDist += (_tDist - _sDist) * smooth;
            _sWhistleAmp += (_tWhistleAmp - _sWhistleAmp) * smooth;
            _sWhistleFreq += (_tWhistleFreq - _sWhistleFreq) * smooth;
            _sNoiseColor += (_tNoiseColor - _sNoiseColor) * smooth;
            _sMove += (_tMove - _sMove) * smooth * 4f;

            float signal;
            if (useClip)
            {
                float sum = 0f;
                for (int c = 0; c < channels; c++) sum += data[i + c];
                signal = sum / channels;
            }
            else
            {
                signal = st != null ? SynthStation(st, sr) : 0f;
            }

            _lp1 += (signal - _lp1) * lpCoef;
            _lp2 += (_lp1 - _lp2) * lpCoef;
            _hp += (_lp2 - _hp) * hpCoef;
            signal = _lp2 - _hp;

            signal = Distort(signal, _sDist);

            float white = (float)(_rng.NextDouble() * 2.0 - 1.0);
            _noiseLp += (white - _noiseLp) * _sNoiseColor;
            if (_rng.NextDouble() < crackleProb + _sMove * 250f / sr)
                _crackle = (float)(_rng.NextDouble() * 2.0 - 1.0) * (0.5f + _sMove);
            _crackle *= 0.97f;
            float noise = (_noiseLp * 0.7f + white * 0.15f * _sNoiseColor) * _sNoise + _crackle * 0.5f * Mathf.Max(_sNoise, _sMove * 0.5f);

            _whistlePhase += _sWhistleFreq / sr;
            if (_whistlePhase > 1f) _whistlePhase -= 1f;
            float whistle = Mathf.Sin(2f * Mathf.PI * _whistlePhase) * _sWhistleAmp;

            float mix = (signal * _sStation + noise + whistle) * masterVolume + Chime(sr) * 0.35f;
            mix = Mathf.Clamp(mix, -1f, 1f);

            for (int c = 0; c < channels; c++) data[i + c] = mix;
        }
    }

    float Distort(float x, float d)
    {
        if (d < 0.001f) return x;

        float drive = 1f + d * d * 40f;
        x = (float)System.Math.Tanh(x * drive) * Mathf.Lerp(1f, 0.35f, d);

        float levels = Mathf.Pow(2f, Mathf.Lerp(16f, 2.5f, d));
        x = Mathf.Round(x * levels) / levels;

        int holdLen = 1 + (int)(d * d * 14f);
        if (++_holdCounter >= holdLen) { _holdCounter = 0; _heldSample = x; }
        return _heldSample;
    }

    float SynthStation(Station st, float sr)
    {
        double t = _synthSample++ / (double)sr;
        double stepLen = 60.0 / st.bpm / 2.0;
        long stepAbs = (long)(t / stepLen);
        float local = (float)(t - stepAbs * stepLen);

        float mel = 0f;
        float f = st.noteFreq[(int)(stepAbs % st.noteFreq.Length)];
        if (f > 0f)
        {
            _melPhase += f / sr;
            if (_melPhase > 1f) _melPhase -= 1f;
            float env = Mathf.Exp(-local * st.decay) * Mathf.Min(1f, local * 200f);
            mel = Osc(st.wave, _melPhase) * env;
        }

        long barStep = stepAbs / 4;
        float bassLocal = (float)(t - barStep * 4 * stepLen);
        float bf = st.bassFreq[(int)(barStep % st.bassFreq.Length)];
        _bassPhase += bf / sr;
        if (_bassPhase > 1f) _bassPhase -= 1f;
        float bass = Mathf.Sin(2f * Mathf.PI * _bassPhase) * Mathf.Exp(-bassLocal * 2f) * Mathf.Min(1f, bassLocal * 100f);

        return mel * 0.35f + bass * 0.4f;
    }

    static float Osc(int wave, float phase)
    {
        switch (wave)
        {
            case 1: return 4f * Mathf.Abs(phase - 0.5f) - 1f;
            case 2: return (float)System.Math.Tanh(3.0 * Mathf.Sin(2f * Mathf.PI * phase)) * 0.7f;
            default: return Mathf.Sin(2f * Mathf.PI * phase);
        }
    }

    float Chime(float sr)
    {
        if (_chimeTrigger) { _chimeTrigger = false; _chimeT = 0f; }
        if (_chimeT > 1.5f) return 0f;

        float t = _chimeT;
        _chimeT += 1f / sr;

        float a = Mathf.Sin(2f * Mathf.PI * 880f * t) * Mathf.Exp(-t * 5f);
        float b = t > 0.15f ? Mathf.Sin(2f * Mathf.PI * 1318.5f * t) * Mathf.Exp(-(t - 0.15f) * 4f) : 0f;
        float c = t > 0.30f ? Mathf.Sin(2f * Mathf.PI * 1760f * t) * Mathf.Exp(-(t - 0.30f) * 3f) : 0f;
        return (a + b + c) * Mathf.Min(1f, t * 400f);
    }
}