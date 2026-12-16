using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using Minis;
using UnityEngine.Serialization;

/// <summary>
/// Gra "stare radio" – wyłącznie dźwiękowa, nic nie jest rysowane na ekranie.
///
/// Przebieg rundy:
///  1. BEEPY      – radio milknie, słychać losową liczbę beepów (1–8). Zapamiętaj ją.
///  2. SZUKANIE   – dwoma pokrętłami szukasz ukrytej stacji:
///                  Pokrętło 1 – CZĘSTOTLIWOŚĆ: czy stację w ogóle słychać (szum vs. sygnał),
///                               w pobliżu słychać gwizd – im bliżej, tym niższy.
///                  Pokrętło 2 – PRZESTER: daleko od celu stacja jest przesterowana,
///                               na celu gra czysto.
///                  Utrzymaj oba pokrętła na celu przez `lockHoldTime` s → dźwięk "złapano".
///  3. ODPOWIEDŹ  – naciśnij przycisk o numerze równym liczbie beepów (1–8).
///                  Dobrze → poziom zaliczony, nowa runda. Źle → dźwięk błędu.
///
/// Bez MIDI: strzałki ←/→ = częstotliwość, ↓/↑ = przester, klawisze 1–8 = przyciski,
/// R = powtórz beepy, Spacja = nowa runda.
/// ENTER = start; kolejny ENTER = stop + reset (cisza); następny ENTER = start od poziomu 1.
/// </summary>
[RequireComponent(typeof(AudioSource))]
public class RadioTuner : MonoBehaviour
{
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

    [Header("MIDI – przyciski odpowiedzi 1–8")]
    [Tooltip("Numery nut (Note On) przycisków 1..8. -1 = nieużywany. Sprawdź numery skryptem CallbackTest ([PAD ON] Numer nuty).")]
    public int[] answerNotes = { 36, 37, 38, 39, 40, 41, 42, 43 };

    [Tooltip("Jeśli przyciski wysyłają CC zamiast nut: numery CC przycisków 1..8. -1 = nieużywany.")]
    public int[] answerCCs = { -1, -1, -1, -1, -1, -1, -1, -1 };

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

    [Tooltip("Pauza po poprawnej odpowiedzi przed nową rundą (s).")]
    [FormerlySerializedAs("celebrateTime")]
    public float celebrateTime = 2.5f;

    [Header("Beepy")]
    [Range(1, 8)] public int minBeeps = 1;
    [Range(1, 8)] public int maxBeeps = 8;

    [Tooltip("Odstęp między beepami (s).")]
    public float beepInterval = 0.45f;

    [Tooltip("Częstotliwość beepa (Hz).")]
    public float beepPitch = 1000f;

    [Tooltip("Zła odpowiedź = od razu nowa runda (nowa liczba beepów). Odznacz, żeby można było próbować dalej.")]
    public bool newRoundOnWrong = true;

    [Header("Dźwięk")]
    [Range(0f, 1f)] public float masterVolume = 0.6f;

    [Tooltip("Opcjonalnie: własne nagrania stacji. Puste = proceduralne melodyjki.")]
    public AudioClip[] stationClips;

    [Header("Debug (tylko konsola edytora)")]
    [Tooltip("Wypisuj pozycję celu w konsoli przy każdej nowej stacji.")]
    public bool logTarget = false;

    [Tooltip("Wypisuj w konsoli cyfrę (przycisk 1–8), którą trzeba nacisnąć, żeby zaliczyć rundę.")]
    public bool logAnswer = true;

    // ---------- stan gry (wątek główny) ----------
    float _knobA = 0.5f, _knobB = 0.5f;
    float _prevKnobA = 0.5f, _prevKnobB = 0.5f;
    float _targetA, _targetB;
    float _holdTimer;
    int _level = 1;
    int _beepCount;
    bool _warnedNoKeyboard, _replayingBeeps;
    Coroutine _roundRoutine;
    readonly Dictionary<int, bool> _ccPressed = new Dictionary<int, bool>();

    enum Phase { Idle, Beeping, Searching, AwaitAnswer, Feedback }
    Phase _phase = Phase.Idle;

    enum Sfx { None = 0, Beep = 1, Found = 2, Correct = 3, Wrong = 4 }
    AudioSource _source;
    readonly HashSet<MidiDevice> _devices = new HashSet<MidiDevice>();

    // ---------- parametry przekazywane do wątku audio ----------
    volatile float _tStation, _tNoise, _tDist = 1f, _tWhistleAmp, _tWhistleFreq = 1000f, _tNoiseColor = 0.3f, _tMove, _tRadio;
    volatile bool _sfxTrigger, _useClip, _resetSynth;
    volatile int _sfxKind;
    volatile Station _station;

    // ---------- stan wątku audio ----------
    int _sampleRate;
    float _sStation, _sNoise, _sDist = 1f, _sWhistleAmp, _sWhistleFreq = 1000f, _sNoiseColor = 0.3f, _sMove, _sRadio;
    int _playingSfx;
    float _lp1, _lp2, _hp, _noiseLp, _crackle, _heldSample;
    int _holdCounter;
    float _whistlePhase, _melPhase, _bassPhase;
    long _synthSample;
    float _sfxT = 10f;
    System.Random _rng = new System.Random();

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
        _phase = Phase.Idle;
        _tRadio = 0f;
        Debug.Log("[Radio] Naciśnij Enter, żeby zacząć.");
    }

    // Enter przełącza: wyłączona → START, włączona → STOP + reset (cisza, czeka na Enter).
    void ToggleGame()
    {
        if (_phase == Phase.Idle) StartGame();
        else StopGame();
    }

    void StartGame()
    {
        ResetState();
        Debug.Log("[Radio] START – poziom 1.");
        StartRound();
    }

    void StopGame()
    {
        ResetState();
        _phase = Phase.Idle;
        _source.Stop();
        Debug.Log("[Radio] STOP – gra zresetowana. Naciśnij Enter, żeby zacząć od nowa.");
    }

    void ResetState()
    {
        StopAllCoroutines();
        _roundRoutine = null;
        _replayingBeeps = false;
        _ccPressed.Clear();
        _level = 1;
        _holdTimer = 0f;
        _tRadio = 0f;
        _playingSfx = 0;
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
        int n = cc.controlNumber;

        // Przycisk odpowiedzi wysyłający CC – reagujemy na moment wciśnięcia.
        int answerIndex = System.Array.IndexOf(answerCCs, n);
        if (answerIndex >= 0)
        {
            bool pressed = value > 0.5f;
            _ccPressed.TryGetValue(n, out bool wasPressed);
            _ccPressed[n] = pressed;
            if (pressed && !wasPressed) Answer(answerIndex + 1);
            return;
        }

        // Tryb nauki: pierwsze ruszone pokrętło = częstotliwość, drugie = przester.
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
        int index = System.Array.IndexOf(answerNotes, note.noteNumber);
        if (index >= 0) Answer(index + 1);
        else Debug.Log($"[Radio] Nuta {note.noteNumber} nie jest przypisana do żadnego przycisku 1–8.");
    }

    // =====================================================================
    // Logika gry
    // =====================================================================

    void Update()
    {
        HandleKeyboard();

        float dA = Mathf.Abs(_knobA - _targetA);
        float dB = Mathf.Abs(_knobB - _targetB);

        // Obecność stacji (pokrętło częstotliwości) i czystość (przester), 0..1 z gładkim kształtem.
        float presence = SmoothStep01(1f - dA / frequencyWidth);
        float clarity = SmoothStep01(1f - dB / distortionWidth);
        float quality = presence * clarity;

        // Słaby "przeciek" stacji słychać już z daleka (2,5× szerokość pasma).
        float bleed = SmoothStep01(1f - dA / (frequencyWidth * 2.5f));
        _tStation = Mathf.Max(presence * Mathf.Lerp(0.35f, 1f, clarity), bleed * 0.12f);

        _tNoise = Mathf.Lerp(0.9f, 0.04f, Mathf.Lerp(presence * 0.6f, 1f, quality));

        // Barwa szumu "ciepło-zimno": daleko od stacji ostry syk, bliżej coraz głuchszy szum.
        _tNoiseColor = Mathf.Lerp(0.06f, 0.7f, Mathf.Clamp01(dA / 0.5f));

        // Kręcenie pokrętłem = trzeszczenie (słychać od razu, że coś się dzieje).
        float dt = Mathf.Max(Time.deltaTime, 0.0001f);
        float knobSpeed = (Mathf.Abs(_knobA - _prevKnobA) + Mathf.Abs(_knobB - _prevKnobB)) / dt;
        _prevKnobA = _knobA;
        _prevKnobB = _knobB;
        _tMove = Mathf.Clamp01(knobSpeed * 6f);

        // Przester: 0 = czysto (na celu), 1 = maksymalnie zniekształcone.
        _tDist = 1f - clarity;

        // Gwizd interferencji: słychać go w paśmie stacji, wysokość zależy od odstrojenia.
        float tol = CurrentTolerance();
        bool inBand = dA < frequencyWidth;
        _tWhistleFreq = Mathf.Lerp(60f, 2500f, Mathf.Clamp01(dA / frequencyWidth));
        _tWhistleAmp = inBand && dA > tol ? 0.06f * presence * (1f - presence) * 4f : 0f;

        // Sprawdzenie dostrojenia
        if (_phase == Phase.Searching)
        {
            if (dA < tol && dB < tol * 2f)
            {
                _holdTimer += Time.deltaTime;
                if (_holdTimer >= lockHoldTime) StationFound();
            }
            else
            {
                _holdTimer = Mathf.Max(0f, _holdTimer - Time.deltaTime * 2f);
            }
        }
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

        if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame)
        {
            ToggleGame();
            return;
        }

        if (_phase == Phase.Idle) return;

        float step = keyboardSpeed * Time.deltaTime;
        if (kb.shiftKey.isPressed) step *= 0.2f; // precyzyjnie

        if (kb.rightArrowKey.isPressed) _knobA = Mathf.Clamp01(_knobA + step);
        if (kb.leftArrowKey.isPressed) _knobA = Mathf.Clamp01(_knobA - step);
        if (kb.upArrowKey.isPressed) _knobB = Mathf.Clamp01(_knobB + step);
        if (kb.downArrowKey.isPressed) _knobB = Mathf.Clamp01(_knobB - step);

        if (kb.leftArrowKey.wasReleasedThisFrame || kb.rightArrowKey.wasReleasedThisFrame)
            Debug.Log($"[Radio] Częstotliwość: {_knobA:F3}");
        if (kb.upArrowKey.wasReleasedThisFrame || kb.downArrowKey.wasReleasedThisFrame)
            Debug.Log($"[Radio] Przester: {_knobB:F3}");

        // Przyciski 1–8 (rząd cyfr i klawiatura numeryczna)
        for (int i = 0; i < 8; i++)
        {
            if (kb[Key.Digit1 + i].wasPressedThisFrame || kb[Key.Numpad1 + i].wasPressedThisFrame)
                Answer(i + 1);
        }

        if (kb.rKey.wasPressedThisFrame && !_replayingBeeps && (_phase == Phase.Searching || _phase == Phase.AwaitAnswer))
            StartCoroutine(ReplayBeeps());

        if (kb.spaceKey.wasPressedThisFrame && _phase != Phase.Beeping)
            StartRound();
    }

    // =====================================================================
    // Rundy
    // =====================================================================

    void StartRound()
    {
        if (_roundRoutine != null) StopCoroutine(_roundRoutine);
        _roundRoutine = StartCoroutine(RoundIntro());
    }

    IEnumerator RoundIntro()
    {
        _phase = Phase.Beeping;
        _beepCount = Random.Range(Mathf.Clamp(minBeeps, 1, 8), Mathf.Clamp(maxBeeps, 1, 8) + 1);
        NewStation();
        Debug.Log($"[Radio] Runda {_level} – start.");
        if (logAnswer) Debug.Log($"[DEBUG] Poprawna odpowiedź: {_beepCount}");

        yield return PlayBeeps(_beepCount, true);

        _phase = Phase.Searching;
        _tRadio = 1f;
        _roundRoutine = null;
    }

    // muteRadio = wycisz radio na czas beepów (na starcie rundy).
    IEnumerator PlayBeeps(int count, bool muteRadio)
    {
        if (muteRadio) _tRadio = 0f;
        yield return new WaitForSeconds(0.6f);

        for (int i = 0; i < count; i++)
        {
            PlaySfx(Sfx.Beep);
            yield return new WaitForSeconds(beepInterval);
        }

        yield return new WaitForSeconds(0.5f);
    }

    IEnumerator ReplayBeeps()
    {
        _replayingBeeps = true;
        yield return PlayBeeps(_beepCount, false);
        _replayingBeeps = false;
    }

    void StationFound()
    {
        _phase = Phase.AwaitAnswer;
        PlaySfx(Sfx.Found);
        Debug.Log("[Radio] Złapano stację! Naciśnij przycisk z liczbą beepów (1–8).");
        if (logAnswer) Debug.Log($"[DEBUG] Wpisz: {_beepCount}");
    }

    void Answer(int button)
    {
        if (_phase != Phase.AwaitAnswer)
        {
            Debug.Log(_phase == Phase.Idle
                ? "[Radio] Gra nie wystartowała – naciśnij Enter."
                : $"[Radio] Przycisk {button} – najpierw znajdź stację.");
            return;
        }

        if (button == _beepCount)
        {
            PlaySfx(Sfx.Correct);
            Debug.Log($"[Radio] Dobrze ({button})! Poziom {_level} zaliczony.");
            _level++;
            _roundRoutine = StartCoroutine(NextRoundAfter(celebrateTime));
        }
        else
        {
            PlaySfx(Sfx.Wrong);
            Debug.Log($"[Radio] Źle – naciśnięto {button}, było {_beepCount}.");
            if (newRoundOnWrong) _roundRoutine = StartCoroutine(NextRoundAfter(1.5f));
        }
    }

    IEnumerator NextRoundAfter(float seconds)
    {
        _phase = Phase.Feedback;
        yield return new WaitForSeconds(seconds);
        _roundRoutine = null;
        StartRound();
    }

    void PlaySfx(Sfx kind)
    {
        _sfxKind = (int)kind;
        _sfxTrigger = true;
    }

    float CurrentTolerance()
    {
        return Mathf.Max(minLockTolerance, lockTolerance * Mathf.Pow(toleranceShrinkPerLevel, _level - 1));
    }

    void NewStation()
    {
        _holdTimer = 0f;
        _targetA = RandomAwayFrom(_knobA, 0.3f);
        _targetB = RandomAwayFrom(_knobB, 0.2f);
        if (logTarget) Debug.Log($"[Radio] Cel: częstotliwość {_targetA:F3}, przester {_targetB:F3}");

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

        _source.Play();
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
        int[] scale = { 0, 2, 4, 7, 9, 12, 14, 16 };       // pentatonika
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
        const float smooth = 0.0015f;   // wygładzanie parametrów (brak trzasków przy kręceniu)
        float hpCoef = 1f - Mathf.Exp(-2f * Mathf.PI * 250f / sr);
        float lpCoef = 1f - Mathf.Exp(-2f * Mathf.PI * 6000f / sr);
        float crackleProb = 6f / sr;    // ~6 trzasków na sekundę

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
            _sRadio += (_tRadio - _sRadio) * smooth;

            // --- sygnał stacji ---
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

            // "radiowe" pasmo: stały dolnoprzepustowy + górnoprzepustowy
            _lp1 += (signal - _lp1) * lpCoef;
            _lp2 += (_lp1 - _lp2) * lpCoef;
            _hp += (_lp2 - _hp) * hpCoef;
            signal = _lp2 - _hp;

            // --- przester ---
            signal = Distort(signal, _sDist);

            // --- szum eteru ---
            float white = (float)(_rng.NextDouble() * 2.0 - 1.0);
            _noiseLp += (white - _noiseLp) * _sNoiseColor;
            // trzaski: tło + dużo więcej, gdy kręcimy pokrętłem
            if (_rng.NextDouble() < crackleProb + _sMove * 250f / sr)
                _crackle = (float)(_rng.NextDouble() * 2.0 - 1.0) * (0.5f + _sMove);
            _crackle *= 0.97f;
            float noise = (_noiseLp * 0.7f + white * 0.15f * _sNoiseColor) * _sNoise + _crackle * 0.5f * Mathf.Max(_sNoise, _sMove * 0.5f);

            // --- gwizd interferencji ---
            _whistlePhase += _sWhistleFreq / sr;
            if (_whistlePhase > 1f) _whistlePhase -= 1f;
            float whistle = Mathf.Sin(2f * Mathf.PI * _whistlePhase) * _sWhistleAmp;

            float mix = (signal * _sStation + noise + whistle) * _sRadio * masterVolume + SfxSample(sr) * 0.35f;
            mix = Mathf.Clamp(mix, -1f, 1f);

            for (int c = 0; c < channels; c++) data[i + c] = mix;
        }
    }

    // d = 0 → czysto, d = 1 → mocny overdrive + obcięcie bitów + obniżenie próbkowania
    float Distort(float x, float d)
    {
        if (d < 0.001f) return x;

        // overdrive (miękkie obcinanie)
        float drive = 1f + d * d * 40f;
        x = (float)System.Math.Tanh(x * drive) * Mathf.Lerp(1f, 0.35f, d);

        // obcięcie bitów (bitcrush)
        float levels = Mathf.Pow(2f, Mathf.Lerp(16f, 2.5f, d));
        x = Mathf.Round(x * levels) / levels;

        // obniżenie częstotliwości próbkowania (sample & hold)
        int holdLen = 1 + (int)(d * d * 14f);
        if (++_holdCounter >= holdLen) { _holdCounter = 0; _heldSample = x; }
        return _heldSample;
    }

    float SynthStation(Station st, float sr)
    {
        double t = _synthSample++ / (double)sr;
        double stepLen = 60.0 / st.bpm / 2.0;   // ósemki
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
            case 1: return 4f * Mathf.Abs(phase - 0.5f) - 1f;                               // trójkąt
            case 2: return (float)System.Math.Tanh(3.0 * Mathf.Sin(2f * Mathf.PI * phase)) * 0.7f; // miękki prostokąt
            default: return Mathf.Sin(2f * Mathf.PI * phase);
        }
    }

    // Efekty: beep, "złapano stację", dobra odpowiedź, zła odpowiedź.
    float SfxSample(float sr)
    {
        if (_sfxTrigger) { _sfxTrigger = false; _playingSfx = _sfxKind; _sfxT = 0f; }
        if (_playingSfx == 0) return 0f;

        float t = _sfxT;
        _sfxT += 1f / sr;
        float attack = Mathf.Min(1f, t * 400f);
        const float TwoPi = 2f * Mathf.PI;

        switch ((Sfx)_playingSfx)
        {
            case Sfx.Beep:
            {
                const float len = 0.15f;
                if (t > len) { _playingSfx = 0; return 0f; }
                float release = Mathf.Clamp01((len - t) * 200f);
                return Mathf.Sin(TwoPi * beepPitch * t) * attack * release * 1.4f;
            }

            case Sfx.Found: // dwa krótkie, wznoszące się tony
            {
                if (t > 0.6f) { _playingSfx = 0; return 0f; }
                float a = Mathf.Sin(TwoPi * 660f * t) * Mathf.Exp(-t * 8f);
                float b = t > 0.12f ? Mathf.Sin(TwoPi * 990f * t) * Mathf.Exp(-(t - 0.12f) * 8f) : 0f;
                return (a + b) * attack;
            }

            case Sfx.Correct: // trzy wznoszące się tony
            {
                if (t > 1.5f) { _playingSfx = 0; return 0f; }
                float a = Mathf.Sin(TwoPi * 880f * t) * Mathf.Exp(-t * 5f);
                float b = t > 0.15f ? Mathf.Sin(TwoPi * 1318.5f * t) * Mathf.Exp(-(t - 0.15f) * 4f) : 0f;
                float c = t > 0.30f ? Mathf.Sin(TwoPi * 1760f * t) * Mathf.Exp(-(t - 0.30f) * 3f) : 0f;
                return (a + b + c) * attack;
            }

            case Sfx.Wrong: // dwa niskie, brzęczące tony
            {
                if (t > 0.6f) { _playingSfx = 0; return 0f; }
                bool gap = t > 0.22f && t < 0.3f;
                float f = t < 0.26f ? 180f : 140f;
                float buzz = (float)System.Math.Tanh(4.0 * Mathf.Sin(TwoPi * f * t)) * 0.6f;
                return gap ? 0f : buzz * attack * Mathf.Clamp01((0.6f - t) * 20f);
            }
        }

        _playingSfx = 0;
        return 0f;
    }
}
