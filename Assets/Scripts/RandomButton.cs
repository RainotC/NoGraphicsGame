using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;
using Minis;

[RequireComponent(typeof(AudioSource))]
public class RandomButton : MonoBehaviour
{
    [Header("Połączenie z RadioTuner (główna pętla)")]
    [Tooltip("Przeciągnij tu obiekt ze skryptem RadioTuner. Radio włączy się dopiero po zakończeniu wszystkich brzęczeń.")]
    [SerializeField] private RadioTuner radioTuner;
    [SerializeField] private bool stopRadioDuringBuzzes = true;
    [SerializeField] private bool stopRadioOnVictory = true;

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

    [Tooltip("Jeśli zaznaczone, gracz musi poczekać, aż skończą się wszystkie brzęczenia.")]
    [SerializeField] private bool blockInputDuringBuzzes = false;

    [Header("Dźwięki wygranej / pomyłki")]
    [SerializeField] private AudioSource audioSource;
    [SerializeField] private AudioClip victoryClip;
    [SerializeField] private AudioClip wrongClip;

    [Header("Przebieg gry")]
    [SerializeField] private bool autoRollNextTarget = true;
    [SerializeField] private float delayBeforeNextTarget = 1.5f;

    [Header("Zdarzenia")]
    public UnityEvent<int> onNewTargetRolled;
    public UnityEvent onBuzzesStarted;
    public UnityEvent onBuzzesFinished;
    public UnityEvent onVictory;
    public UnityEvent onWrongButton;

    private readonly HashSet<MidiDevice> _registeredDevices = new HashSet<MidiDevice>();
    private Coroutine _nextRoundCoroutine;
    private AudioClip _buzzClip;
    private float _cachedFrequency;
    private float _cachedDuration;
    private float _cachedVolume;

    private int _remainingBuzzes;
    private int _playedBuzzCount;
    private float _buzzTimer;
    private bool _isPlayingBuzzes;
    private bool _roundCompleted;

    public int TargetButtonNumber => targetButtonNumber;
    public bool IsPlayingBuzzes => _isPlayingBuzzes;

    void Awake()
    {
        if (audioSource == null)
            audioSource = GetComponent<AudioSource>();

        EnsureBuzzClip();

        if (playBuzzOnRoll && stopRadioDuringBuzzes && radioTuner != null)
        {
            radioTuner.waitForExternalStart = true;
            radioTuner.StopRadio();
        }
    }

    void Start()
    {
        RollNewTarget();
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

        if (_nextRoundCoroutine != null)
        {
            StopCoroutine(_nextRoundCoroutine);
            _nextRoundCoroutine = null;
        }
    }

    void OnDestroy()
    {
        if (_buzzClip != null)
            Destroy(_buzzClip);
    }

    void Update()
    {
        if (!_isPlayingBuzzes) return;

        float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);
        _buzzTimer -= dt;

        if (_buzzTimer <= 0f)
        {
            if (_remainingBuzzes > 0)
            {
                PlaySingleBuzz();
                _remainingBuzzes--;

                if (_remainingBuzzes > 0)
                {
                    _buzzTimer = buzzDuration + pauseBetweenBuzzes;
                }
                else
                {
                    _buzzTimer = buzzDuration + delayAfterLastBuzz;
                }
            }
            else
            {
                FinishBuzzSequence();
            }
        }
    }

    [ContextMenu("Losuj nowy przycisk")]
    public void RollNewTarget()
    {
        if (padNoteNumbers == null || padNoteNumbers.Length == 0)
        {
            Debug.LogError("[MIDI Gra] Tablica padNoteNumbers jest pusta!");
            return;
        }

        if (_nextRoundCoroutine != null)
        {
            StopCoroutine(_nextRoundCoroutine);
            _nextRoundCoroutine = null;
        }

        StopBuzzes();
        _roundCompleted = false;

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
            radioTuner.StopRadio();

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

        if (_roundCompleted) return;
        if (blockInputDuringBuzzes && _isPlayingBuzzes) return;

        int pressedIndex = System.Array.IndexOf(padNoteNumbers, note.noteNumber);
        if (pressedIndex == -1) return;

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
            _nextRoundCoroutine = StartCoroutine(NextRoundRoutine());
    }

    private void HandleWrongButton(int pressedButtonNumber)
    {
        Debug.Log($"[MIDI Gra] Pudło! Naciśnięto {pressedButtonNumber}, a celem jest {targetButtonNumber}.");

        if (audioSource != null && wrongClip != null)
            audioSource.PlayOneShot(wrongClip);

        onWrongButton?.Invoke();
    }

    private IEnumerator NextRoundRoutine()
    {
        yield return new WaitForSecondsRealtime(delayBeforeNextTarget);
        _nextRoundCoroutine = null;
        RollNewTarget();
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