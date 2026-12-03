using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Production-grade Animator wrapper supporting state hashing, per-layer queuing,
/// interrupts, layer weight fading, and re-entrancy-safe callbacks with zero runtime GC allocations.
/// </summary>
[RequireComponent(typeof(Animator))]
public sealed class AnimationController : MonoBehaviour
{
    [Tooltip("Default fade duration when returning to a previous looping animation.")]
    [Min(0f)]
    [SerializeField] private float defaultLoopFadeInDuration = 0.2f;

    [Tooltip("Default fade-in duration for non-base layer weights.")]
    [Min(0f)]
    [SerializeField] private float defaultLayerFadeInDuration = 0.1f;

    [Tooltip("Default fade-out duration for non-base layer weights when a layer becomes idle.")]
    [Min(0f)]
    [SerializeField] private float defaultLayerFadeOutDuration = 0.2f;

    private const float EntryTimeoutBuffer = 0.5f;
    private const float MinEntryTimeout = 1.0f;

    private static readonly Dictionary<string, int> HashCache = new Dictionary<string, int>(StringComparer.Ordinal);

    private Animator _animator;
    private LayerChannel[] _layers = Array.Empty<LayerChannel>();

    private enum LayerPhase
    {
        Idle,
        Entering,
        Playing
    }

    private struct AnimationRequest
    {
        public int StateHash;
        public string StateName;
        public float FadeDuration;
        public bool Loop;
        public bool ReturnToPrevious;
        public bool LockLayer;
        public Action OnComplete;
    }

    private sealed class LayerChannel
    {
        public readonly List<AnimationRequest> Queue = new List<AnimationRequest>(4);
        public AnimationRequest ActiveRequest;
        public AnimationRequest LastLoopRequest;
        public bool HasLastLoop;

        public LayerPhase Phase;
        public bool IsLocked;
        public int StartFrame;
        public float StateElapsed;
        public int Version;

        public bool IsFadingWeight;
        public float FadeStartWeight;
        public float FadeTargetWeight;
        public float FadeElapsed;
        public float FadeDuration;

        public void ResetAll()
        {
            Version++;
            Queue.Clear();
            ActiveRequest = default;
            LastLoopRequest = default;
            HasLastLoop = false;
            Phase = LayerPhase.Idle;
            IsLocked = false;
            StartFrame = -1;
            StateElapsed = 0f;
            IsFadingWeight = false;
        }
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStaticState()
    {
        HashCache.Clear();
    }

    private void Awake()
    {
        EnsureInitialized();
    }

    private void OnDisable()
    {
        for (int i = 0; i < _layers.Length; i++)
        {
            _layers[i].ResetAll();
        }
    }

    private void Update()
    {
        if (!IsValidForExecution()) return;

        EnsureLayersMatchAnimator();

        float dt = Time.deltaTime;
        for (int layer = 0; layer < _layers.Length; layer++)
        {
            var channel = _layers[layer];
            UpdateWeightFade(layer, channel, dt);
            UpdatePlayback(layer, channel, dt);
        }
    }

    // --- QUERIES ---

    public bool IsLayerLocked(int layer) => IsValidLayer(layer) && _layers[layer].IsLocked;
    public bool IsLayerPlaying(int layer) => IsValidLayer(layer) && _layers[layer].Phase != LayerPhase.Idle;

    public int GetActiveStateHash(int layer)
    {
        if (!IsValidForExecution() || !IsValidLayer(layer)) return 0;
        return _animator.GetCurrentAnimatorStateInfo(layer).shortNameHash;
    }

    // --- PLAYBACK ---

    public void Play(string stateName, int layer = 0, float fadeDuration = 0.1f,
                     bool loop = false, bool returnToPrevious = false,
                     bool lockLayer = false, Action onComplete = null)
    {
        if (string.IsNullOrEmpty(stateName))
        {
            Debug.LogWarning("[AnimationController] Play called with null or empty state name.", this);
            return;
        }

        if (!IsValidForExecution() || !IsValidLayer(layer)) return;
        if (_layers[layer].IsLocked) return;

        KillLayerActivity(layer);
        Queue(stateName, layer, fadeDuration, loop, returnToPrevious, lockLayer, onComplete);
    }

    public void Queue(string stateName, int layer = 0, float fadeDuration = 0.1f,
                      bool loop = false, bool returnToPrevious = false,
                      bool lockLayer = false, Action onComplete = null)
    {
        if (string.IsNullOrEmpty(stateName))
        {
            Debug.LogWarning("[AnimationController] Queue called with null or empty state name.", this);
            return;
        }

        if (!IsValidForExecution() || !IsValidLayer(layer)) return;

        var request = new AnimationRequest
        {
            StateHash = GetHash(stateName),
            StateName = stateName,
            FadeDuration = Mathf.Max(0f, fadeDuration),
            Loop = loop,
            ReturnToPrevious = returnToPrevious,
            LockLayer = lockLayer,
            OnComplete = onComplete
        };

        _layers[layer].Queue.Add(request);
        StartNext(layer);
    }

    public void InterruptLayer(int layer, float fadeOutDuration = 0.2f, bool force = false)
    {
        if (!IsValidForExecution() || !IsValidLayer(layer)) return;

        var channel = _layers[layer];
        if (channel.IsLocked && !force) return;

        KillLayerActivity(layer);
        channel.HasLastLoop = false;
        channel.LastLoopRequest = default;

        StartWeightFade(layer, channel, 0f, fadeOutDuration);
    }

    // --- PARAMETERS ---

    public void SetFloat(string param, float value)
    {
        if (IsValidForExecution() && !string.IsNullOrEmpty(param))
            _animator.SetFloat(GetHash(param), value);
    }

    public void SetBool(string param, bool value)
    {
        if (IsValidForExecution() && !string.IsNullOrEmpty(param))
            _animator.SetBool(GetHash(param), value);
    }

    public void SetInt(string param, int value)
    {
        if (IsValidForExecution() && !string.IsNullOrEmpty(param))
            _animator.SetInteger(GetHash(param), value);
    }

    public void SetTrigger(string param)
    {
        if (IsValidForExecution() && !string.IsNullOrEmpty(param))
            _animator.SetTrigger(GetHash(param));
    }

    // --- INTERNAL ENGINE ---

    private void StartNext(int layer)
    {
        if (!IsValidForExecution()) return;

        var channel = _layers[layer];
        if (channel.Phase != LayerPhase.Idle) return;

        while (channel.Queue.Count > 0)
        {
            var req = channel.Queue[0];
            channel.Queue.RemoveAt(0);

            if (!_animator.HasState(layer, req.StateHash))
            {
                Debug.LogError($"[AnimationController] State '{req.StateName}' not found on layer {layer}.", this);
                int version = ++channel.Version;
                req.OnComplete?.Invoke();
                if (channel.Version != version || !IsValidForExecution()) return;
                continue;
            }

            if (req.Loop)
            {
                channel.LastLoopRequest = new AnimationRequest
                {
                    StateHash = req.StateHash,
                    StateName = req.StateName,
                    FadeDuration = defaultLoopFadeInDuration,
                    Loop = true
                };
                channel.HasLastLoop = true;
            }

            channel.ActiveRequest = req;
            channel.Phase = LayerPhase.Entering;
            channel.IsLocked = req.LockLayer;
            channel.StartFrame = Time.frameCount;
            channel.StateElapsed = 0f;
            channel.Version++;

            StartWeightFade(layer, channel, 1f, defaultLayerFadeInDuration);
            _animator.CrossFadeInFixedTime(req.StateHash, req.FadeDuration, layer, 0f);
            return;
        }
    }

    private void UpdatePlayback(int layer, LayerChannel channel, float dt)
    {
        if (channel.Phase == LayerPhase.Idle) return;

        // Wait one frame so the Animator evaluates CrossFadeInFixedTime before we inspect state info.
        if (Time.frameCount == channel.StartFrame) return;

        var req = channel.ActiveRequest;
        bool inTransition = _animator.IsInTransition(layer);
        var currentInfo = _animator.GetCurrentAnimatorStateInfo(layer);

        if (channel.Phase == LayerPhase.Entering)
        {
            if (!inTransition && MatchesHash(currentInfo, req.StateHash))
            {
                if (req.Loop)
                {
                    CompleteActiveRequest(layer, channel);
                    return;
                }

                channel.Phase = LayerPhase.Playing;
                // Fall through so ultra-short clips that already reached >= 1.0 finish without a 1-frame delay.
            }
            else
            {
                if (_animator.speed > 0f)
                {
                    channel.StateElapsed += dt;
                    float timeout = Mathf.Max(req.FadeDuration + EntryTimeoutBuffer, MinEntryTimeout);
                    if (channel.StateElapsed >= timeout)
                    {
                        Debug.LogWarning($"[AnimationController] Timed out waiting to enter state '{req.StateName}' on layer {layer}.", this);
                        CompleteActiveRequest(layer, channel);
                    }
                }
                return;
            }
        }

        // LayerPhase.Playing (non-looping clips)
        if (!MatchesHash(currentInfo, req.StateHash))
        {
            // An Animator transition moved the layer out of this state.
            CompleteActiveRequest(layer, channel);
            return;
        }

        if (!inTransition && currentInfo.normalizedTime >= 1f)
        {
            CompleteActiveRequest(layer, channel);
        }
    }

    private void CompleteActiveRequest(int layer, LayerChannel channel)
    {
        var completed = channel.ActiveRequest;

        channel.ActiveRequest = default;
        channel.Phase = LayerPhase.Idle;
        channel.IsLocked = false;
        int version = ++channel.Version;

        completed.OnComplete?.Invoke();

        // Abort post-completion logic if the callback triggered Play, Queue, InterruptLayer, or OnDisable.
        if (channel.Version != version || !IsValidForExecution()) return;

        if (!completed.Loop)
        {
            if (completed.ReturnToPrevious && channel.HasLastLoop)
            {
                channel.Queue.Insert(0, channel.LastLoopRequest);
            }
            else if (channel.Queue.Count == 0)
            {
                StartWeightFade(layer, channel, 0f, defaultLayerFadeOutDuration);
            }
        }

        StartNext(layer);
    }

    private void KillLayerActivity(int layer)
    {
        var channel = _layers[layer];
        channel.Version++;
        channel.Queue.Clear();
        channel.ActiveRequest = default;
        channel.Phase = LayerPhase.Idle;
        channel.IsLocked = false;
        channel.IsFadingWeight = false;
    }

    private void StartWeightFade(int layer, LayerChannel channel, float targetWeight, float duration)
    {
        // Unity ignores SetLayerWeight on Base Layer (0).
        if (layer == 0) return;

        float currentWeight = _animator.GetLayerWeight(layer);
        if (duration <= 0f || Mathf.Approximately(currentWeight, targetWeight))
        {
            _animator.SetLayerWeight(layer, targetWeight);
            channel.IsFadingWeight = false;
            return;
        }

        channel.FadeStartWeight = currentWeight;
        channel.FadeTargetWeight = targetWeight;
        channel.FadeElapsed = 0f;
        channel.FadeDuration = duration;
        channel.IsFadingWeight = true;
    }

    private void UpdateWeightFade(int layer, LayerChannel channel, float dt)
    {
        if (!channel.IsFadingWeight || layer == 0) return;

        channel.FadeElapsed += dt;
        float t = Mathf.Clamp01(channel.FadeElapsed / channel.FadeDuration);
        _animator.SetLayerWeight(layer, Mathf.Lerp(channel.FadeStartWeight, channel.FadeTargetWeight, t));

        if (t >= 1f)
        {
            channel.IsFadingWeight = false;
        }
    }

    // --- HELPERS ---

    private void EnsureInitialized()
    {
        if (_animator == null) _animator = GetComponent<Animator>();
        EnsureLayersMatchAnimator();
    }

    private void EnsureLayersMatchAnimator()
    {
        if (_animator == null) return;

        int layerCount = _animator.layerCount;
        if (_layers.Length == layerCount) return;

        var resized = new LayerChannel[layerCount];
        for (int i = 0; i < layerCount; i++)
        {
            resized[i] = i < _layers.Length ? _layers[i] : new LayerChannel();
        }
        _layers = resized;
    }

    private bool IsValidForExecution()
    {
        if (!isActiveAndEnabled) return false;
        EnsureInitialized();
        return _animator != null && _animator.enabled && _animator.runtimeAnimatorController != null;
    }

    private bool IsValidLayer(int layer)
    {
        EnsureInitialized();
        if (_animator != null && layer >= 0 && layer < _layers.Length) return true;
        Debug.LogWarning($"[AnimationController] Invalid layer {layer}.", this);
        return false;
    }

    private static bool MatchesHash(in AnimatorStateInfo stateInfo, int targetHash)
    {
        return stateInfo.shortNameHash == targetHash || stateInfo.fullPathHash == targetHash;
    }

    private static int GetHash(string name)
    {
        if (!HashCache.TryGetValue(name, out int hash))
        {
            hash = Animator.StringToHash(name);
            HashCache[name] = hash;
        }
        return hash;
    }
}
