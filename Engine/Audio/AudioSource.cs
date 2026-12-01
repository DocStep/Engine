using Newtonsoft.Json;
using Silk.NET.OpenAL;

namespace Engine.Audio;


/// <summary>Owns one OpenAL source. Spatial sounds need MONO clips, OpenAL does not pan stereo.</summary>
public class AudioSource : Component, IUpdate {

    public AudioClip? Clip;
    [Range(0f, 1f)] public float Volume = 1f;
    /// <summary>0 = 2D (no distance attenuation), 1 = 3D (fully positional).</summary>
    [Range(0f, 1f)] public float SpatialBlend = 1f;
    /// <summary>Distance at which a fully 3D sound becomes inaudible.</summary>
    public float Radius = 20f;
    [Range(0.1f, 3f)] public float Pitch = 1f;
    public bool Loop;
    public bool PlayAtAwake = true;

    [Hide] uint src;
    [Hide] AL al = null!;
    [Hide] AudioManager? manager;
    [Hide] string? loadedClipPath;
    [Hide] bool initialized;
    [Hide] bool pendingPlay;

    [Hide, JsonIgnore]
    public bool IsPlaying {
        get {
            if (!initialized) return false;
            al.GetSourceProperty(src, GetSourceInteger.SourceState, out int s);
            return s == (int)SourceState.Playing;
        }
    }

    public override void OnAdd () {
        try {
            manager = AudioManager.EnsureCreated();
            al = manager.AL;
            src = al.GenSource();
            manager.Register(src);
            initialized = true;
            loadedClipPath = Clip?.Path;
            Apply();
            if (PlayAtAwake) {
                if (manager.IsPaused) pendingPlay = true;
                else Play();
            }
        } catch (Exception exception) {
            Log.log($"Audio source could not start: {exception.Message}", LogType.warning);
            if (initialized) {
                manager?.Unregister(src);
                al.SourceStop(src);
                al.SetSourceProperty(src, SourceInteger.Buffer, 0);
                al.DeleteSource(src);
            }
            initialized = false;
        }
    }

    public override void OnRemove () {
        if (!initialized) return;
        manager?.Unregister(src);
        al.SourceStop(src);
        al.SetSourceProperty(src, SourceInteger.Buffer, 0);
        al.DeleteSource(src);
        loadedClipPath = null;
        initialized = false;
    }

    protected override void OnEnabledChanged (bool enabled) {
        Apply();
    }

    public void Play () {
        if (!initialized || Clip is null || manager?.IsPaused == true) return;
        pendingPlay = false;
        al.SourceStop(src);
        al.SetSourceProperty(src, SourceInteger.Buffer, (int)Clip.Buffer);
        Apply();
        al.SourcePlay(src);
    }

    public void Pause () { if (initialized) al.SourcePause(src); }
    public void Stop () { if (initialized) al.SourceStop(src); }

    public void Update () {
        if (!initialized) return;
        if (pendingPlay && manager?.IsPaused == false) Play();
        SyncClipReference();
        Apply();
    }

    void SyncClipReference () {
        string? path = Clip?.Path;
        if (path == loadedClipPath) return;
        al.SourceStop(src);
        al.SetSourceProperty(src, SourceInteger.Buffer, 0);
        loadedClipPath = path;
    }

    void Apply () {
        if (!initialized) return;

        float blend = Math.Clamp(SpatialBlend, 0f, 1f);
        Vector3 offset = gameObject.Transform.Position - manager!.ListenerPosition;
        float distance = offset.Length();
        float attenuation = Radius <= 0f ? 1f : Math.Clamp(1f - distance/Radius, 0f, 1f);
        float gain = Volume*Mathf.Lerp(1f, attenuation, blend);
        Vector3 relative = offset*blend;

        al.SetSourceProperty(src, SourceBoolean.SourceRelative, true);
        al.SetSourceProperty(src, SourceVector3.Position, relative.X, relative.Y, -relative.Z); // LH to OpenAL RH
        al.SetSourceProperty(src, SourceFloat.Gain, Enabled ? gain : 0f);
        al.SetSourceProperty(src, SourceFloat.Pitch, Math.Clamp(Pitch, 0.01f, 4f));
        al.SetSourceProperty(src, SourceBoolean.Looping, Loop);
        al.SetSourceProperty(src, SourceFloat.ReferenceDistance, 1f);
        al.SetSourceProperty(src, SourceFloat.MaxDistance, Math.Max(Radius, 0.01f));
        al.SetSourceProperty(src, SourceFloat.RolloffFactor, 0f);
    }

}
