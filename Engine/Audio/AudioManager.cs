using Silk.NET.OpenAL;

namespace Engine.Audio;


public unsafe class AudioManager {
    public AudioManager () {
        Instance = this;
        AL = AL.GetApi(true);
        ALC = ALContext.GetApi(true);
        device = ALC.OpenDevice("");
        context = ALC.CreateContext(device, null);
        ALC.MakeContextCurrent(context);

        for (int i = 0; i < pool.Length; i++) {
            pool[i] = AL.GenSource();
            sources.Add(pool[i]);
        }

        if (Windows.Window is not null) Windows.Window.FocusChanged += SetFocused;
    }

    public static AudioManager Instance = null!;

    /// <summary>Returns the active manager, creating one on first use.</summary>
    public static AudioManager EnsureCreated () {
        if (Instance is null) new AudioManager();
        return Instance;
    }

    [Hide] public readonly AL AL = null!;
    [Hide] public readonly ALContext ALC = null!;

    private Device* device;
    private Context* context;
    private uint[] pool = new uint[32];
    private int next;

    private readonly HashSet<uint> sources = new();
    private readonly HashSet<uint> pauseSources = new();
    private float master = 1f;
    private bool focused = true;
    private bool paused;
    private bool muteWhenUnfocused = true;
    private float unfocusedVolume = 0.5f;

    /// <summary>Whether engine-owned looping sources are currently paused.</summary>
    public bool IsPaused => paused;

    /// <summary>Duck the listener instead of pausing sources when the window loses focus.</summary>
    public bool MuteWhenUnfocused {
        get => muteWhenUnfocused;
        set { muteWhenUnfocused = value; ApplyListenerGain(); }
    }

    /// <summary>Listener gain multiplier while the window is unfocused, 0 to 1.</summary>
    public float UnfocusedVolume {
        get => unfocusedVolume;
        set { unfocusedVolume = Math.Clamp(value, 0f, 1f); ApplyListenerGain(); }
    }

    /// <summary>Global volume, 0 to 1.</summary>
    public float MasterVolume {
        get => master;
        set { master = Math.Clamp(value, 0f, 1f); ApplyListenerGain(); }
    }

    /// <summary>Last position passed to <see cref="UpdateListener"/>.</summary>
    public Vector3 ListenerPosition { get; private set; }

    /// <summary>Register an engine-owned source for pause handling.</summary>
    public void Register (uint src) {
        sources.Add(src);
        pauseSources.Add(src);
        if (paused) AL.SourcePause(src);
    }
    public void Unregister (uint src) {
        sources.Remove(src);
        pauseSources.Remove(src);
    }

    /// <summary>Pause/resume looping AudioSource components with the engine.</summary>
    public void SetPaused (bool value) {
        if (paused == value) return;
        paused = value;
        foreach (uint src in pauseSources) {
            AL.GetSourceProperty(src, GetSourceInteger.SourceState, out int state);
            if (paused) {
                if (state == (int)SourceState.Playing) AL.SourcePause(src);
            } else if (state == (int)SourceState.Paused) {
                AL.SourcePlay(src);
            }
        }
    }

    /// <summary>Call once per frame with the camera transform.</summary>
    public void UpdateListener (Vector3 pos, Vector3 forward, Vector3 up) {
        ListenerPosition = pos;
        AL.SetListenerProperty(ListenerVector3.Position, pos.X, pos.Y, -pos.Z);
        float* ori = stackalloc float[6] { forward.X, forward.Y, -forward.Z, up.X, up.Y, -up.Z };
        AL.SetListenerProperty(ListenerFloatArray.Orientation, ori);
    }


    /// <summary>Fire-and-forget one-shot. Steals the oldest source when the pool is full.</summary>
    public void PlayOneShot (AudioClip clip, Vector3 position, float volume = 1f, float pitch = 1f) {
        if (paused) return;

        uint src = pool[next];
        next = (next + 1) % pool.Length;

        AL.SourceStop(src);
        AL.SetSourceProperty(src, SourceInteger.Buffer, (int)clip.Buffer);
        AL.SetSourceProperty(src, SourceBoolean.SourceRelative, false);
        AL.SetSourceProperty(src, SourceVector3.Position, position.X, position.Y, -position.Z); // LH to OpenAL RH
        AL.SetSourceProperty(src, SourceFloat.Gain, volume);
        AL.SetSourceProperty(src, SourceFloat.Pitch, pitch);
        AL.SetSourceProperty(src, SourceBoolean.Looping, false);
        AL.SourcePlay(src);
    }

    /// <summary>Call from the window FocusChanged event. Ducks the listener while unfocused.</summary>
    public void SetFocused (bool focused) {
        if (this.focused == focused) return;
        this.focused = focused;
        ApplyListenerGain();
    }

    void ApplyListenerGain () {
        float gain = focused || !muteWhenUnfocused ? master : master*unfocusedVolume;
        AL.SetListenerProperty(ListenerFloat.Gain, gain);
    }

    public void Shutdown () {
        if (Windows.Window is not null) Windows.Window.FocusChanged -= SetFocused;
        foreach (uint s in sources) {
            AL.SourceStop(s);
            AL.DeleteSource(s);
        }
        sources.Clear();
        pauseSources.Clear();
        ALC.MakeContextCurrent(null);
        ALC.DestroyContext(context);
        ALC.CloseDevice(device);
        Instance = null!;
    }

}
