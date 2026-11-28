namespace SkyrimMCP.Voice;

/// <summary>A synthesized voice line on disk: a 16-bit mono PCM .wav, and a .lip file when one could be made.</summary>
public sealed record VoiceClip(string WavPath, string? LipPath, double Seconds);

/// <summary>
/// Text to speech for character lines. FEAT-293 implements it (ElevenLabs, the player's own key); the dialogue export
/// (FEAT-294) uses it to voice custom lines when it is set up and writes text-only lines when it isn't.
/// </summary>
public interface IVoiceSynth
{
    /// <summary>Whether a key and a voice are set up, with the reason when not.</summary>
    (bool Ready, string? Why) Check();

    /// <summary>Speaks text in the given voice into a new .wav in outputFolder; null with a reason on failure.</summary>
    Task<(VoiceClip? Clip, string? Why)> SynthesizeAsync(string text, string voiceId, string outputFolder, CancellationToken ct);
}
