using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using Minis;

public class CallbackTest : MonoBehaviour
{
    private readonly HashSet<MidiDevice> _registeredDevices = new HashSet<MidiDevice>();

    void OnEnable()
    {
        InputSystem.onDeviceChange += OnDeviceChange;

        // Sprawdź urządzenia MIDI, które były już podłączone przed startem gry
        foreach (var device in InputSystem.devices)
        {
            if (device is MidiDevice midiDevice)
                RegisterDevice(midiDevice);
        }

        if (_registeredDevices.Count == 0)
            Debug.LogWarning("[MIDI] Nie wykryto jeszcze żadnego urządzenia MIDI. Upewnij się, że kontroler jest podłączony i żaden DAW go nie blokuje.");
    }

    void OnDisable()
    {
        InputSystem.onDeviceChange -= OnDeviceChange;

        foreach (var midiDevice in _registeredDevices)
        {
            UnregisterDevice(midiDevice);
        }
        _registeredDevices.Clear();
    }

    private void OnDeviceChange(InputDevice device, InputDeviceChange change)
    {
        if (device is not MidiDevice midiDevice) return;

        if (change == InputDeviceChange.Added)
        {
            RegisterDevice(midiDevice);
        }
        else if (change == InputDeviceChange.Removed)
        {
            UnregisterDevice(midiDevice);
            _registeredDevices.Remove(midiDevice);
            Debug.Log($"[MIDI] Odłączono urządzenie: {midiDevice.displayName}");
        }
    }

    private void RegisterDevice(MidiDevice midiDevice)
    {
        if (!_registeredDevices.Add(midiDevice)) return;

        midiDevice.onWillNoteOn += OnWillNoteOn;
        midiDevice.onWillNoteOff += OnWillNoteOff;
        midiDevice.onWillControlChange += OnWillControlChange;

        Debug.Log($"[MIDI] Podłączono urządzenie: {midiDevice.displayName} (Kanał: {midiDevice.channel})");
    }

    private void UnregisterDevice(MidiDevice midiDevice)
    {
        if (midiDevice == null) return;

        midiDevice.onWillNoteOn -= OnWillNoteOn;
        midiDevice.onWillNoteOff -= OnWillNoteOff;
        midiDevice.onWillControlChange -= OnWillControlChange;
    }

    // Pady (wciśnięcie)
    private void OnWillNoteOn(MidiNoteControl note, float velocity)
    {
        Debug.Log($"[PAD ON] Numer nuty: {note.noteNumber} ({note.shortDisplayName}) | Siła (velocity): {velocity:F2}");
    }

    // Pady (puszczenie)
    private void OnWillNoteOff(MidiNoteControl note)
    {
        Debug.Log($"[PAD OFF] Numer nuty: {note.noteNumber} ({note.shortDisplayName})");
    }

    // Pokrętła (Control Change / CC)
    private void OnWillControlChange(MidiValueControl cc, float value)
    {
        Debug.Log($"[POKRĘTŁO CC] Numer CC: {cc.controlNumber} | Wartość: {value:F2}");
    }
}