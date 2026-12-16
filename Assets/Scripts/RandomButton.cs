using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;
using Minis;

[RequireComponent(typeof(AudioSource))]
public class RandomButton : MonoBehaviour
{
    [Header("Start i Pauza gry")]
    [Tooltip("Klawisz uruchamiający grę oraz przełączający pauzę.")]
    [SerializeField] private Key startPauseKey = Key.Enter;
    [SerializeField] private bool alsoAllowNumpadEnter = true;

    [Header("Połączenie z RadioTuner (główna pętla)")]
    [Tooltip("Przeciągnij tu obiekt ze skryptem RadioTuner.")]
    [SerializeField] private RadioTuner radioTuner;
    [SerializeField] private bool stopRadioDuringBuzzes = true;
    [SerializeField] private bool stopRadioOnVictory = true;

    [Tooltip("Jeśli zaznaczone, naciśnięcie przycisku MIDI 1-8 jest możliwe dopiero po ustawieniu obu pokręteł w RadioTuner.")]
    [SerializeField] private bool requireRadioTunedToPressButton = true;

    [Header("Mapowanie przycisków 1 - 8 na numery nut MIDI")]
    [Tooltip("Wpisz numery nut (noteNumber), jakie wysyłają Twoje pady od 1 do 8.")]
    [SerializeField] private int[] padNoteNumbers = new int[8] { 36, 37, 38, 39, 40, 41, 42, 43 };

    [SerializeField] private bool logMidiNotes = true;
    [SerializeField] private bool logBuzzes = true;

    [Header("Aktualny cel (1 - 8)")]
    [SerializeField] private int targetButtonNumber;

    [Header("Brzęczenie generowane przez silnik")]
    [SerializeField] private bool playBuzzOnRoll = true;
    [Range(60f, 800f)]
    [SerializeField] private float buzzFrequency = 150f;
    [Range(0.05f, 0.5f)]
    [SerializeField] private float buzzDuration = 0.15f;
    [Range(0.05f, 1.0f)]
    [SerializeField] private float pauseBetweenBuzzes = 0.25f;
    [Range(0f, 1f)]
    [SerializeField] private float delayAfterLastBuzz = 0.25f;
    [Range(0f, 1f)]
    [SerializeField] private float buzzVolume = 0.5f;

    [Header("Dźwięki wygranej / pomyłki / blokady")]
    [SerializeField] private AudioSource audioSource;
    [SerializeField] private AudioClip victoryClip;
    [SerializeField] private AudioClip wrongClip;
    [SerializeField] private AudioClip lockedClip;

    [Header("Przebieg gry")]
    [SerializeField] private bool autoRollNextTarget = true;
    [SerializeField] private float delayBeforeNextTarget = 1.5f;

    [Header("Zdarzenia")]
    public UnityEvent onGameStarted;
    public UnityEvent onGamePaused;
    public UnityEvent onGameResumed;
    public UnityEvent<int> onNewTargetRolled;
    public UnityEvent onBuzzesStarted;
    public UnityEvent onBuzzesFinished;
    public UnityEvent onLockedButtonPressed;
    public UnityEvent onVictory;
    public UnityEvent onWrongButton;

    private readonly HashSet<MidiDevice> _registeredDevices = new HashSet<MidiDevice>();
    private AudioClip _buzzClip;
    private float _cachedFrequency;
    private float _cachedDuration;
    private float _cachedVolume;

    private bool _gameStarted;
    private bool _isPaused;
    private int _remainingBuzzes;
    private int _playedBuzzCount;
    private float _buzzTimer;
    private bool _isPlayingBuzzes;
    private bool _roundCompleted;
    private bool _waitingForNextRound;
    private float _nextRoundTimer;

    public int TargetButtonNumber => targetButtonNumber;
    public bool IsGameStarted => _gameStarted;
    public bool IsPaused => _isPaused;
    public bool IsPlayingBuzzes => _isPlayingBuzzes;

    void Awake()
    {
        if (audioSource == null)
            audioSource = GetComponent<AudioSource>();

        EnsureBuzzClip();

        if (radioTuner != null)
        {
            radioTuner.waitForExternalStart = true;
            radioTuner.waitForExternalAdvance = true;
            radioTuner.StopRadio();
        }
    }

    void Start()
    {
        Debug.Log($"[MIDI Gra] Gra gotowa. Naciśnij {startPauseKey}, aby rozpocząć.");
    }

    void OnEnable()
    {
        InputSystem.onDeviceChange += OnDeviceChange;

        foreach (var device in InputSystem.devices)
        {
            if (device is MidiDevice midiDevice)
                RegisterDevice(midiDevice);
        }
    }

    void OnDisable()
    {
        InputSystem.onDeviceChange -= OnDeviceChange;

        foreach (var midiDevice in _registeredDevices)
            UnregisterDevice(midiDevice);

        _registeredDevices.Clear();
        StopBuzzes();
    }

    void OnDestroy()
    {
        if (_buzzClip != null)
            Destroy(_buzzClip);
    }

    void Update()
    {
        HandleStartPauseInput();

        if (!_gameStarted || _isPaused) return;

        float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);

        if (_waitingForNextRound)
        {
            _nextRoundTimer -= dt;
            if (_nextRoundTimer <= 0f)
            {
                _waitingForNextRound = false;
                RollNewTarget(advanceRadioLevel: true);
            }
            return;
        }

        if (!_isPlayingBuzzes) return;

        _buzzTimer -= dt;

        if (_buzzTimer <= 0f)
        {
            if (_remainingBuzzes > 0)
            {
                PlaySingleBuzz();
                _remainingBuzzes--;

                if (_remainingBuzzes > 0)
                    _buzzTimer = buzzDuration + pauseBetweenBuzzes;
                else
                    _buzzTimer = buzzDuration + delayAfterLastBuzz;
            }
            else
            {
                FinishBuzzSequence();
            }
        }
    }

    private void HandleStartPauseInput()
    {
        var kb = Keyboard.current;
        if (kb == null) return;

        bool pressed = kb[startPauseKey].wasPressedThisFrame;
        if (!pressed && startPauseKey == Key.Enter && alsoAllowNumpadEnter)
            pressed = kb.numpadEnterKey.wasPressedThisFrame;

        if (pressed)
            ToggleStartPause();
    }

    public void ToggleStartPause()
    {
        if (!_gameStarted)
            StartGame();
        else if (_isPaused)
            ResumeGame();
        else
            PauseGame();
    }

    public void StartGame()
    {
        _gameStarted = true;
        _isPaused = false;
        Debug.Log("[MIDI Gra] Gra rozpoczęta!");
        onGameStarted?.Invoke();

        RollNewTarget(advanceRadioLevel: false);
    }

    public void PauseGame()
    {
        if (!_gameStarted || _isPaused) return;
        _isPaused = true;

        if (audioSource != null && audioSource.isPlaying)
            audioSource.Pause();

        if (radioTuner != null)
            radioTuner.PauseRadio();

        Debug.Log("[MIDI Gra] PAUZA. Naciśnij Enter, aby wznowić.");
        onGamePaused?.Invoke();
    }

    public void ResumeGame()
    {
        if (!_gameStarted || !_isPaused) return;
        _isPaused = false;

        if (audioSource != null)
            audioSource.UnPause();

        if (radioTuner != null && !_isPlayingBuzzes && !_waitingForNextRound)
            radioTuner.ResumeRadio();

        Debug.Log("[MIDI Gra] WZNOWIONO GRĘ.");
        onGameResumed?.Invoke();
    }

    [ContextMenu("Losuj nowy przycisk")]
    public void RollNewTarget()
    {
        RollNewTarget(advanceRadioLevel: false);
    }

    private void RollNewTarget(bool advanceRadioLevel)
    {
        if (padNoteNumbers == null || padNoteNumbers.Length == 0)
        {
            Debug.LogError("[MIDI Gra] Tablica padNoteNumbers jest pusta!");
            return;
        }

        StopBuzzes();
        _waitingForNextRound = false;
        _roundCompleted = false;

        if (radioTuner != null)
            radioTuner.PrepareNewStation(advanceRadioLevel);

        int randomIndex = Random.Range(0, padNoteNumbers.Length);
        targetButtonNumber = randomIndex + 1;

        Debug.Log($"[MIDI Gra] Wylosowany cel: przycisk {targetButtonNumber} (Nuta MIDI: {padNoteNumbers[randomIndex]})");
        onNewTargetRolled?.Invoke(targetButtonNumber);

        if (playBuzzOnRoll)
            ReplayBuzzes();
        else if (radioTuner != null)
            radioTuner.StartRadio();
    }

    [ContextMenu("Powtórz brzęczenie")]
    public void ReplayBuzzes()
    {
        if (targetButtonNumber <= 0) return;

        if (stopRadioDuringBuzzes && radioTuner != null)
            radioTuner.PauseRadio();

        EnsureBuzzClip();
        _remainingBuzzes = targetButtonNumber;
        _playedBuzzCount = 0;
        _buzzTimer = 0.1f;
        _isPlayingBuzzes = true;

        onBuzzesStarted?.Invoke();
    }

    private void FinishBuzzSequence()
    {
        _isPlayingBuzzes = false;
        _remainingBuzzes = 0;

        Debug.Log("[MIDI Buzz] Koniec brzęczeń -> uruchamiam RadioTuner.");

        if (radioTuner != null)
            radioTuner.StartRadio();

        onBuzzesFinished?.Invoke();
    }

    private void StopBuzzes()
    {
        _remainingBuzzes = 0;
        _buzzTimer = 0f;
        _isPlayingBuzzes = false;
    }

    private void PlaySingleBuzz()
    {
        EnsureBuzzClip();
        _playedBuzzCount++;

        if (logBuzzes)
            Debug.Log($"[MIDI Buzz] Brzęczenie {_playedBuzzCount}/{targetButtonNumber}");

        if (audioSource != null && _buzzClip != null)
            audioSource.PlayOneShot(_buzzClip);
    }

    private void EnsureBuzzClip()
    {
        if (_buzzClip != null &&
            Mathf.Approximately(_cachedFrequency, buzzFrequency) &&
            Mathf.Approximately(_cachedDuration, buzzDuration) &&
            Mathf.Approximately(_cachedVolume, buzzVolume))
        {
            return;
        }

        if (_buzzClip != null)
            Destroy(_buzzClip);

        _cachedFrequency = buzzFrequency;
        _cachedDuration = buzzDuration;
        _cachedVolume = buzzVolume;

        _buzzClip = CreateBuzzClip(buzzFrequency, buzzDuration, buzzVolume);
    }

    private AudioClip CreateBuzzClip(float frequency, float duration, float volume)
    {
        int sampleRate = 44100;
        int sampleCount = Mathf.Max(1, Mathf.RoundToInt(sampleRate * duration));
        float[] samples = new float[sampleCount];

        int fadeSamples = Mathf.Min(sampleCount / 4, Mathf.RoundToInt(sampleRate * 0.01f));

        for (int i = 0; i < sampleCount; i++)
        {
            float t = (float)i / sampleRate;
            float phase = 2f * Mathf.PI * frequency * t;

            float wave = (Mathf.Sin(phase) + 0.45f * Mathf.Sin(3f * phase) + 0.25f * Mathf.Sin(5f * phase)) / 1.7f;

            float envelope = 1f;
            if (fadeSamples > 0)
            {
                if (i < fadeSamples)
                    envelope = (float)i / fadeSamples;
                else if (i > sampleCount - fadeSamples)
                    envelope = (float)(sampleCount - i) / fadeSamples;
            }

            samples[i] = wave * envelope * volume;
        }

        AudioClip clip = AudioClip.Create("ProceduralBuzz", sampleCount, 1, sampleRate, false);
        clip.SetData(samples, 0);
        return clip;
    }

    private void OnWillNoteOn(MidiNoteControl note, float velocity)
    {
        if (velocity <= 0f) return;

        if (logMidiNotes)
            Debug.Log($"[MIDI PAD] Wciśnięto nutę: {note.noteNumber} ({note.shortDisplayName})");

        if (!_gameStarted || _isPaused || _roundCompleted || _waitingForNextRound) return;

        int pressedIndex = System.Array.IndexOf(padNoteNumbers, note.noteNumber);
        if (pressedIndex == -1) return;

        // Blokada przycisków dopóki gracz nie ustawi obu pokręteł w RadioTuner
        if (requireRadioTunedToPressButton && radioTuner != null && !radioTuner.IsStationLocked)
        {
            Debug.Log("[MIDI Gra] Przyciski zablokowane! Najpierw dostrój oba pokrętła w RadioTuner.");

            if (audioSource != null && lockedClip != null)
                audioSource.PlayOneShot(lockedClip);

            onLockedButtonPressed?.Invoke();
            return;
        }

        int pressedButtonNumber = pressedIndex + 1;

        if (pressedButtonNumber == targetButtonNumber)
            HandleVictory(pressedButtonNumber);
        else
            HandleWrongButton(pressedButtonNumber);
    }

    private void HandleVictory(int pressedButtonNumber)
    {
        _roundCompleted = true;
        StopBuzzes();

        if (stopRadioOnVictory && radioTuner != null)
            radioTuner.StopRadio();

        Debug.Log($"[MIDI Gra] ZWYCIĘSTWO! Naciśnięto właściwy przycisk: {pressedButtonNumber}");

        if (audioSource != null)
        {
            if (victoryClip != null)
                audioSource.PlayOneShot(victoryClip);
            else if (audioSource.clip != null)
                audioSource.Play();
        }

        onVictory?.Invoke();

        if (autoRollNextTarget)
        {
            _waitingForNextRound = true;
            _nextRoundTimer = delayBeforeNextTarget;
        }
    }

    private void HandleWrongButton(int pressedButtonNumber)
    {
        Debug.Log($"[MIDI Gra] Pudło! Naciśnięto {pressedButtonNumber}, a celem jest {targetButtonNumber}.");

        if (audioSource != null && wrongClip != null)
            audioSource.PlayOneShot(wrongClip);

        onWrongButton?.Invoke();
    }

    private void OnDeviceChange(InputDevice device, InputDeviceChange change)
    {
        if (device is not MidiDevice midiDevice) return;

        if (change == InputDeviceChange.Added)
            RegisterDevice(midiDevice);
        else if (change == InputDeviceChange.Removed)
        {
            UnregisterDevice(midiDevice);
            _registeredDevices.Remove(midiDevice);
        }
    }

    private void RegisterDevice(MidiDevice midiDevice)
    {
        if (!_registeredDevices.Add(midiDevice)) return;
        midiDevice.onWillNoteOn += OnWillNoteOn;
    }

    private void UnregisterDevice(MidiDevice midiDevice)
    {
        if (midiDevice == null) return;
        midiDevice.onWillNoteOn -= OnWillNoteOn;
    }
}