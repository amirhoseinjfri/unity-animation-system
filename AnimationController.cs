using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// A robust, production-grade Animation Controller.
/// Features: Pooling, Hashing, Layer Queuing, Interrupts, and Identity-Safe Coroutine Management.
/// </summary>
[RequireComponent(typeof(Animator))]
public sealed class AnimationController : MonoBehaviour
{
    private Animator _animator;

    [Tooltip("Default fade duration for looping animations.")]
    [SerializeField] private float defaultLoopFadeInDuration = 0.2f;

    [Tooltip("Default fade-in duration for layer weights.")]
    [SerializeField] private float defaultLayerFadeInDuration = 0.1f;

    private static readonly Dictionary<string, int> StateHashCache = new Dictionary<string, int>(StringComparer.Ordinal);
    private static readonly Dictionary<string, int> ParamHashCache = new Dictionary<string, int>(StringComparer.Ordinal);
    private static readonly Stack<AnimationRequest> RequestPool = new Stack<AnimationRequest>();
    private readonly Dictionary<int, LinkedList<AnimationRequest>> _layerQueues = new Dictionary<int, LinkedList<AnimationRequest>>();
    private readonly Dictionary<int, Coroutine> _layerPlaybackCoroutines = new Dictionary<int, Coroutine>();
    private readonly Dictionary<int, Coroutine> _layerFadeInCoroutines = new Dictionary<int, Coroutine>();
    private readonly Dictionary<int, Coroutine> _layerFadeOutCoroutines = new Dictionary<int, Coroutine>();
    private readonly Dictionary<int, AnimationRequest> _activeRequests = new Dictionary<int, AnimationRequest>();
    private readonly Dictionary<int, AnimationRequest> _lastLoopedStateByLayer = new Dictionary<int, AnimationRequest>();
    private readonly HashSet<int> _lockedLayers = new HashSet<int>();
    private readonly AnimatorClipInfo[] _clipInfoBuffer = new AnimatorClipInfo[1];

    private class AnimationRequest
    {
        public int StateHash;
        public string StateName;
        public bool Loop;
        public bool ReturnToPrevious;
        public float FadeDuration;
        public bool LockLayer;
        public Action OnComplete;

        public void Reset()
        {
            StateHash = 0;
            StateName = null;
            Loop = false;
            ReturnToPrevious = false;
            FadeDuration = 0f;
            LockLayer = false;
            OnComplete = null;
        }
    }

    private void Awake()
    {
        _animator = GetComponent<Animator>();
    }

    private void OnDisable()
    {
        StopAllCoroutines();
        
        _layerPlaybackCoroutines.Clear();
        _layerFadeInCoroutines.Clear();
        _layerFadeOutCoroutines.Clear();
        _activeRequests.Clear();
        _lockedLayers.Clear();

        foreach (var queue in _layerQueues.Values)
        {
            foreach (var request in queue) ReleaseRequest(request);
        }
        _layerQueues.Clear();

        foreach (var request in _lastLoopedStateByLayer.Values) ReleaseRequest(request);
        _lastLoopedStateByLayer.Clear();
    }

    public bool IsLayerLocked(int layer) => _lockedLayers.Contains(layer);
    public bool IsLayerPlaying(int layer) => _layerPlaybackCoroutines.ContainsKey(layer);

    public int GetActiveStateHash(int layer)
    {
        if (!IsValidLayer(layer) || !IsValidForExecution()) return 0;
        return _animator.GetCurrentAnimatorStateInfo(layer).shortNameHash;
    }

    public void Play(string stateName, int layer = 0, float fadeDuration = 0.1f,
                     bool loop = false, bool returnToPrevious = false,
                     bool lockLayer = false, Action onComplete = null)
    {
        if (string.IsNullOrEmpty(stateName))
        {
            Debug.LogWarning("[AnimationController] Play called with null or empty state name.", this);
            return;
        }
        if (!IsValidLayer(layer) || !IsValidForExecution()) return;
        if (IsLayerLocked(layer)) return;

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
        if (!IsValidLayer(layer) || !IsValidForExecution()) return;

        var request = CreateRequest(stateName, fadeDuration, loop, returnToPrevious, lockLayer, onComplete);

        if (loop)
        {
            if (_lastLoopedStateByLayer.TryGetValue(layer, out var oldReq)) ReleaseRequest(oldReq);
            _lastLoopedStateByLayer[layer] = CreateRequest(stateName, defaultLoopFadeInDuration, true, false, false, null);
        }

        GetOrCreateQueue(layer).AddLast(request);
        StartNext(layer);
    }

    public void InterruptLayer(int layer, float fadeOutDuration = 0.2f, bool force = false)
    {
        if (!IsValidLayer(layer) || !IsValidForExecution()) return;
        if (_lockedLayers.Contains(layer) && !force) return;

        if (force) _lockedLayers.Remove(layer);

        KillLayerActivity(layer);

        if (_lastLoopedStateByLayer.TryGetValue(layer, out var loopReq))
        {
            ReleaseRequest(loopReq);
            _lastLoopedStateByLayer.Remove(layer);
        }

        if (fadeOutDuration > 0 && _animator.GetLayerWeight(layer) > 0)
        {
            StopLayerCoroutine(_layerFadeOutCoroutines, layer);
            _layerFadeOutCoroutines[layer] = StartCoroutine(FadeLayerWeightRoutine(layer, 0f, fadeOutDuration));
        }
        else
        {
            SetLayerWeightSafe(layer, 0f);
        }
    }

    // --- PARAMETERS ---
    public void SetFloat(string param, float value) { if (IsValidForExecution()) _animator.SetFloat(GetParamHash(param), value); }
    public void SetBool(string param, bool value) { if (IsValidForExecution()) _animator.SetBool(GetParamHash(param), value); }
    public void SetInt(string param, int value) { if (IsValidForExecution()) _animator.SetInteger(GetParamHash(param), value); }
    public void SetTrigger(string param) { if (IsValidForExecution()) _animator.SetTrigger(GetParamHash(param)); }

    private void StartNext(int layer)
    {
        if (!IsValidForExecution() || _layerPlaybackCoroutines.ContainsKey(layer)) return;

        var queue = GetOrCreateQueue(layer);
        if (queue.Count == 0) 
        {
            _layerQueues.Remove(layer);
            return;
        }

        var req = queue.First.Value;
        queue.RemoveFirst();
        
        _activeRequests[layer] = req;
        _layerPlaybackCoroutines[layer] = StartCoroutine(PlayRoutine(req, layer));
    }

    private void KillLayerActivity(int layer)
    {
        StopLayerCoroutine(_layerPlaybackCoroutines, layer);
        StopLayerCoroutine(_layerFadeInCoroutines, layer);
        StopLayerCoroutine(_layerFadeOutCoroutines, layer);
        d
        _activeRequests.Remove(layer);
        
        ClearQueueAndReleaseRequests(layer);
    }

    private IEnumerator PlayRoutine(AnimationRequest req, int layer)
    {
        try
        {
#if UNITY_EDITOR
            if (!_animator.HasState(layer, req.StateHash))
            {
                Debug.LogError($"[AnimationController] State '{req.StateName}' not found on layer {layer}.", this);
                req.OnComplete?.Invoke();
                yield break;
            }
#endif
            if (req.LockLayer) _lockedLayers.Add(layer);
            
            StopLayerCoroutine(_layerFadeOutCoroutines, layer);
            StopLayerCoroutine(_layerFadeInCoroutines, layer);
            
            _layerFadeInCoroutines[layer] = StartCoroutine(FadeLayerWeightRoutine(layer, 1f, defaultLayerFadeInDuration));

            CrossFadeSafe(req.StateHash, req.FadeDuration, layer);

            if (req.FadeDuration > 0)
                yield return new WaitForSeconds(req.FadeDuration);

            if (!IsValidForExecution()) yield break;

            if (req.Loop)
            {
                req.OnComplete?.Invoke();
                yield break;
            }

            float clipLength = 0f;
            yield return StartCoroutine(GetClipLengthRoutine(layer, req.StateHash, len => clipLength = len));

            if (clipLength <= 0f)
            {
                req.OnComplete?.Invoke();
                yield break;
            }

            float waitTime = Mathf.Max(0f, clipLength - req.FadeDuration);
            if (waitTime > 0) yield return new WaitForSeconds(waitTime);

            if (!IsValidForExecution()) yield break;

            req.OnComplete?.Invoke();

            // Return To Previous
            if (req.ReturnToPrevious && _lastLoopedStateByLayer.TryGetValue(layer, out var lastReq))
            {
                var returnRequest = CreateRequest(lastReq.StateName, lastReq.FadeDuration, lastReq.Loop, false, false, null);
                GetOrCreateQueue(layer).AddFirst(returnRequest);
            }
            else if (GetOrCreateQueue(layer).Count == 0)
            {
                StopLayerCoroutine(_layerFadeOutCoroutines, layer);
                _layerFadeOutCoroutines[layer] = StartCoroutine(FadeLayerWeightRoutine(layer, 0f, 0.2f));
            }
        }
        finally
        {
            _lockedLayers.Remove(layer);
            if (_activeRequests.TryGetValue(layer, out var activeReq) && activeReq == req)
            {
                _activeRequests.Remove(layer);
                _layerPlaybackCoroutines.Remove(layer);
            }
            
            ReleaseRequest(req);
            StartNext(layer);
        }
    }

    private IEnumerator GetClipLengthRoutine(int layer, int targetStateHash, Action<float> callback)
    {
        const float TIMEOUT = 1.0f;
        float elapsed = 0f;

        yield return null; 

        while (elapsed < TIMEOUT)
        {
            if (!IsValidForExecution()) { callback(0f); yield break; }

            var stateInfo = _animator.GetCurrentAnimatorStateInfo(layer);
            
            if (stateInfo.shortNameHash == targetStateHash && !_animator.IsInTransition(layer))
            {
                int count = _animator.GetCurrentAnimatorClipInfo(layer, _clipInfoBuffer);
                if (count > 0 && _clipInfoBuffer[0].clip != null)
                {
                    float globalSpeed = _animator.speed;
                    float stateSpeed = stateInfo.speed;
                    float finalSpeed = Mathf.Abs(stateSpeed * globalSpeed);

                    if (finalSpeed < 0.001f) finalSpeed = 1f;

                    callback(_clipInfoBuffer[0].clip.length / finalSpeed);
                    yield break;
                }
            }
            elapsed += Time.deltaTime;
            yield return null;
        }
        
        callback(0f);
    }

    private IEnumerator FadeLayerWeightRoutine(int layer, float targetWeight, float duration)
    {
        float startWeight = _animator.GetLayerWeight(layer);
        
        if (Mathf.Approximately(startWeight, targetWeight))
            yield break;

        float t = 0f;
        while (t < duration)
        {
            if (!IsValidForExecution()) yield break;
            t += Time.deltaTime;
            SetLayerWeightSafe(layer, Mathf.Lerp(startWeight, targetWeight, t / duration));
            yield return null;
        }
        SetLayerWeightSafe(layer, targetWeight);
    }

    // --- HELPERS ---
    private bool IsValidForExecution() => isActiveAndEnabled && _animator != null && _animator.enabled;

    private bool IsValidLayer(int layer)
    {
        if (_animator != null && layer >= 0 && layer < _animator.layerCount) return true;
        Debug.LogWarning($"[AnimationController] Invalid layer {layer}.", this);
        return false;
    }

    private void StopLayerCoroutine(Dictionary<int, Coroutine> dict, int layer)
    {
        if (dict.TryGetValue(layer, out var c) && c != null) StopCoroutine(c);
        dict.Remove(layer);
    }

    private void ClearQueueAndReleaseRequests(int layer)
    {
        if (_layerQueues.TryGetValue(layer, out var q))
        {
            foreach (var r in q) ReleaseRequest(r);
            q.Clear();
            _layerQueues.Remove(layer);
        }
    }

    private LinkedList<AnimationRequest> GetOrCreateQueue(int layer)
    {
        if (!_layerQueues.TryGetValue(layer, out var q)) _layerQueues[layer] = q = new LinkedList<AnimationRequest>();
        return q;
    }

    private void SetLayerWeightSafe(int layer, float weight) { if (IsValidForExecution()) _animator.SetLayerWeight(layer, weight); }
    private void CrossFadeSafe(int hash, float dur, int layer) { if (IsValidForExecution()) _animator.CrossFadeInFixedTime(hash, dur, layer, 0f); }

    // --- POOLING ---
    private static AnimationRequest CreateRequest(string name, float fade, bool loop, bool retPrev, bool lockL, Action onComp)
    {
        var req = RequestPool.Count > 0 ? RequestPool.Pop() : new AnimationRequest();
        req.StateHash = GetStateHash(name);
        req.StateName = name;
        req.FadeDuration = fade;
        req.Loop = loop;
        req.ReturnToPrevious = retPrev;
        req.LockLayer = lockL;
        req.OnComplete = onComp;
        return req;
    }

    private static void ReleaseRequest(AnimationRequest req)
    {
        if (req == null) return;
        req.Reset();
        RequestPool.Push(req);
    }

    private static int GetStateHash(string name)
    {
        if (!StateHashCache.TryGetValue(name, out var h)) StateHashCache[name] = h = Animator.StringToHash(name);
        return h;
    }

    private static int GetParamHash(string name)
    {
        if (!ParamHashCache.TryGetValue(name, out var h)) ParamHashCache[name] = h = Animator.StringToHash(name);
        return h;
    }
}
