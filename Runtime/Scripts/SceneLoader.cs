using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using HelloDev.Loader;
using PrimeTween;
using Logger = HelloDev.Logging.Logger;
#if UNITY_NETCODE_GAMEOBJECTS
using Unity.Netcode;
#endif
#if ODIN_INSPECTOR
using Sirenix.OdinInspector;
#endif
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;

namespace HelloDev.Loaders
{
    public class SceneLoader : MonoBehaviour, ISceneLoader
    {
        #region Fields

        [SerializeField] private float _minLoadingTime = 5;
        [SerializeField] private AssetReferenceGameObject _loadingScreenReference;

        private readonly SemaphoreSlim _loadingScreenGate = new(1, 1);
        private bool _loadingScreenVisible;
        private GameObject _loadingScreenObject;
        private LoaderOperation<GameObject>? _loadingScreenLoadOp;
        private bool _waitingForMinLoadingTime;

        private readonly List<SceneOperationWrapper> _activeHandles = new();
        private readonly object _handleLock = new();

        private float _globalProgress;
        private float _lastGlobalProgress;
        private Tween _progressTween;

        private CancellationTokenSource _progressCts;

        #endregion

        #region Properties

        public float GlobalProgress => _globalProgress;

        public bool IsLoading
        {
            get
            {
                lock (_handleLock)
                    return _activeHandles.Exists(w => !w.IsDone && w.IsLoading);
            }
        }

        public bool IsUnloading
        {
            get
            {
                lock (_handleLock)
                    return _activeHandles.Exists(w => !w.IsDone && !w.IsLoading);
            }
        }

        public bool IsLoadingScreenActive => _loadingScreenVisible;

#if UNITY_NETCODE_GAMEOBJECTS
        public string GameSceneName => _gameSceneName;
#if ODIN_INSPECTOR
        [SerializeField, ReadOnly] private string _gameSceneName;
#else
        [SerializeField] private string _gameSceneName;
#endif
#endif

        #endregion

        #region Logging

        private static void LogVerbose(string msg) => Logger.LogVerbose("SceneLoader", msg);
        private static void Log(string msg) => Logger.Log("SceneLoader", msg);
        private static void LogWarning(string msg) => Logger.LogWarning("SceneLoader", msg);
        private static void LogError(string msg) => Logger.LogError("SceneLoader", msg);

        #endregion

        #region Public — Load (Async)

        public async UniTask LoadSceneAsync(AssetReference sceneReference, LoadSceneMode loadMode, bool showLoadingScreen = true, bool unloadAll = false, bool useMinLoadingTime = false, CancellationToken token = default)
        {
            if (sceneReference == null)
            {
                LogError("Scene reference is not assigned.");
                return;
            }

            await LoadScenesInternalAsync(new[] { sceneReference }, loadMode, showLoadingScreen, unloadAll, useMinLoadingTime, token);
        }

        public UniTask LoadScenesAsync(AssetReference[] sceneReferences, bool showLoadingScreen = true, bool unloadAll = false, bool useMinLoadingTime = false, CancellationToken token = default)
        {
            // No explicit loadMode from the caller here: when unloadAll is true the first valid
            // scene loads Single and the rest Additive; when false, everything loads Additive.
            return LoadScenesInternalAsync(sceneReferences, LoadSceneMode.Additive, showLoadingScreen, unloadAll, useMinLoadingTime, token);
        }

        public void LoadSceneAsyncForget(AssetReference sceneReference, LoadSceneMode loadMode, bool showLoadingScreen = true, bool unloadAll = false, bool useMinLoadingTime = false)
        {
            if (sceneReference == null || string.IsNullOrEmpty(sceneReference.RuntimeKey.ToString())) return;
            LoadSceneAsync(sceneReference, loadMode, showLoadingScreen, unloadAll, useMinLoadingTime).Forget();
        }

        public void LoadSceneAsyncForget(AssetReference[] sceneReferences, LoadSceneMode loadMode, bool showLoadingScreen = true, bool unloadAll = false, bool useMinLoadingTime = false)
        {
            LoadScenesInternalAsync(sceneReferences, loadMode, showLoadingScreen, unloadAll, useMinLoadingTime, CancellationToken.None).Forget();
        }

        /// <summary>
        /// Single worker behind every load path. When <paramref name="unloadAll"/> is true, the
        /// first valid scene in the array loads Single (implicitly unloading everything else) and
        /// the rest load Additive; <paramref name="uniformLoadMode"/> is ignored in that case.
        /// When false, every scene loads with <paramref name="uniformLoadMode"/> as given by the caller.
        /// </summary>
        private async UniTask LoadScenesInternalAsync(AssetReference[] sceneReferences, LoadSceneMode uniformLoadMode, bool showLoadingScreen, bool unloadAll, bool useMinLoadingTime, CancellationToken token)
        {
            if (sceneReferences == null || sceneReferences.Length == 0)
            {
                LogError("Scene reference array is null or empty.");
                return;
            }

            foreach (var reference in sceneReferences)
                if (reference == null || string.IsNullOrEmpty(reference.RuntimeKey.ToString())) LogWarning("Scene reference is not assigned.");

            if (token.IsCancellationRequested) return;

            float timeStart = Time.time;

            // FIX: Ensure the flag is always cleared even if an exception or cancellation occurs.
            if (useMinLoadingTime)
                _waitingForMinLoadingTime = true;

            try
            {
                if (showLoadingScreen)
                    await ShowLoadingScreenAsync(token);

                List<UniTask> loadTasks = new List<UniTask>();
                bool firstValidUsed = false;

                foreach (var sceneReference in sceneReferences)
                {
                    if (sceneReference == null || string.IsNullOrEmpty(sceneReference.RuntimeKey.ToString()))
                        continue;

                    LoadSceneMode mode = unloadAll ? (firstValidUsed ? LoadSceneMode.Additive : LoadSceneMode.Single) : uniformLoadMode;
                    firstValidUsed = true;

                    var op = Loader.Loader.LoadSceneAsync(sceneReference, mode, activateOnLoad: true);
                    TrackLoadOperation(op, sceneReference.RuntimeKey.ToString());
                    loadTasks.Add(op.ToUniTask(token));
                }

                // Cancel any previous progress update loop to avoid multiple concurrent loops.
                _progressCts?.Cancel();
                _progressCts = new CancellationTokenSource();
                UpdateGlobalProgressAsync(_progressCts.Token).Forget();

                if (useMinLoadingTime)
                {
                    float remaining = Mathf.Max(0, _minLoadingTime - (Time.time - timeStart));
                    loadTasks.Add(LoadingWaitingTimeAsync(remaining, token));
                }

                await UniTask.WhenAll(loadTasks);

                // A Single-mode load unloads other scenes implicitly (outside our tracked Loader flow),
                // so any handle left pointing at a now-unloaded scene needs to be pruned by hand.
                if (unloadAll || uniformLoadMode == LoadSceneMode.Single)
                {
                    PruneStaleHandles();
                    // Also prune Loader's internal tracking so a later load of the same scene works correctly.
                    Loader.Loader.PruneStaleSceneHandles();
                }
            }
            finally
            {
                // Ensure min loading time flag is always cleared.
                _waitingForMinLoadingTime = false;
            }
        }

        #endregion

        #region Public — Unload (Async)

        public async UniTask UnloadSceneAsync(Scene scene, bool showLoadingScreen = true,
            CancellationToken token = default)
        {
            if (!scene.isLoaded)
            {
                LogError($"Scene '{scene.name}' is not loaded or already unloaded.");
                return;
            }

            if (SceneManager.sceneCount <= 1)
            {
                LogError($"Cannot unload '{scene.name}': it's the only scene currently loaded, and Unity won't allow zero scenes. Load the next scene with LoadSceneMode.Single instead, or call LoadScenesAsync(..., unloadAll: true).");
                return;
            }

            if (showLoadingScreen)
                await ShowLoadingScreenAsync(token);

            SceneOperationWrapper wrapper;

            // Use Loader if this scene is tracked, else fallback to Unity SceneManager
            if (Loader.Loader.IsSceneTracked(scene.name))
            {
                var op = Loader.Loader.UnloadSceneByNameAsync(scene.name);
                TrackUnloadOperation(op, scene.name);
                await op.ToUniTask(token: token);
            }
            else
            {
                AsyncOperation unloadOp = SceneManager.UnloadSceneAsync(scene);
                wrapper = new SceneOperationWrapper(unloadOp, scene.name, false);
                AddHandle(wrapper);
                if (unloadOp != null) unloadOp.completed += _ => OnUnloadCompleted();
                else OnUnloadCompleted();
                await UniTask.WaitUntil(() => wrapper.IsDone, cancellationToken: token);
            }

            void OnUnloadCompleted()
            {
                wrapper.IsDone = true;
                OnSceneOperationComplete(wrapper);
            }
        }

        public async UniTask UnloadAllScenesAsync(bool showLoadingScreen, bool hideOnFinish = true, CancellationToken token = default)
        {
            var scenesToUnload = new List<Scene>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded)
                    scenesToUnload.Add(scene);
            }

            if (showLoadingScreen)
                await ShowLoadingScreenAsync(token);

            foreach (var scene in scenesToUnload)
                await UnloadSceneAsync(scene, false, token);

            if (hideOnFinish)
                await HideLoadingScreenAsync(token);
        }

        #endregion

        #region Public — Network (Netcode for GameObjects)

#if UNITY_NETCODE_GAMEOBJECTS
        public void LoadNetworkSceneForget(string sceneName, LoadSceneMode additive)
        {
            LoadNetworkSceneAsync(sceneName, additive).Forget();
        }

        public async UniTask LoadNetworkSceneAsync(string sceneName, LoadSceneMode additive,
            CancellationToken token = default)
        {
            await UniTask.Delay(TimeSpan.FromSeconds(1), cancellationToken: token);
            await UniTask.WaitUntil(() => NetworkManager.Singleton.IsListening, cancellationToken: token);

            if (!NetworkManager.Singleton.IsServer) return;

            NetworkManager.Singleton.SceneManager.OnLoadComplete += OnLoadCompleted;
            NetworkManager.Singleton.SceneManager.OnLoad += OnLoad;

            SceneEventProgressStatus status = NetworkManager.Singleton.SceneManager.LoadScene(sceneName, additive);
            if (status != SceneEventProgressStatus.Started)
                LogError($"Failed to load {sceneName} with a {nameof(SceneEventProgressStatus)}: {status}");
        }

        private void OnLoad(ulong clientId, string sceneName, LoadSceneMode loadSceneMode, AsyncOperation asyncOperation)
        {
            ShowLoadingScreenAsync(CancellationToken.None).Forget();

            var wrapper = new SceneOperationWrapper(asyncOperation, sceneName, true);
            AddHandle(wrapper);

            asyncOperation.completed += _ =>
            {
                wrapper.IsDone = true;
                OnSceneOperationComplete(wrapper);
            };
            UpdateGlobalProgressAsync(CancellationToken.None).Forget();
            // TODO: Hide loading screen when all clients have loaded
        }

        private void OnLoadCompleted(ulong clientId, string sceneName, LoadSceneMode loadSceneMode) { }

#if UNITY_EDITOR
        public UnityEditor.SceneAsset SceneAsset;

        private void OnValidate()
        {
            if (SceneAsset != null)
                _gameSceneName = SceneAsset.name;
        }
#endif
#endif

        #endregion

        #region Public — Loading Screen Control (manual)

        public async UniTask HandleLoadingScreenAsync(bool state, CancellationToken token = default)
        {
            if (state)
                await ShowLoadingScreenAsync(token);
            else
                await HideLoadingScreenAsync(token);
        }

        #endregion

        #region Private — Loading Screen (prefab via Loader)

        // Show/Hide are serialized by _loadingScreenGate: concurrent callers simply queue instead
        // of busy-polling a state enum. Each call is a no-op if the screen is already in the
        // requested state once it acquires the gate.

        private async UniTask ShowLoadingScreenAsync(CancellationToken token)
        {
            await _loadingScreenGate.WaitAsync(token);
            try
            {
                if (_loadingScreenVisible) return;

                // Validate reference before instantiate
                if (_loadingScreenReference == null || !_loadingScreenReference.RuntimeKeyIsValid())
                {
                    LogError("Loading screen reference is null or invalid.");
                    return;
                }

                if (_loadingScreenObject != null)
                {
                    Loader.Loader.ReleaseInstance(_loadingScreenObject);
                    _loadingScreenObject = null;
                    _loadingScreenLoadOp = null;
                }

                _loadingScreenLoadOp = Loader.Loader.InstantiateAsync(_loadingScreenReference);
                if (_loadingScreenLoadOp == null)
                {
                    LogError("Failed to instantiate loading screen via Loader");
                    return;
                }

                _loadingScreenObject = await _loadingScreenLoadOp;
                _loadingScreenObject.SetActive(true);
                _loadingScreenVisible = true;
            }
            catch (OperationCanceledException)
            {
                if (_loadingScreenObject != null)
                    Loader.Loader.ReleaseInstance(_loadingScreenObject);
                _loadingScreenObject = null;
                _loadingScreenLoadOp = null;
                _loadingScreenVisible = false;
                throw;
            }
            finally
            {
                _loadingScreenGate.Release();
            }
        }

        private async UniTask HideLoadingScreenAsync(CancellationToken token)
        {
            await _loadingScreenGate.WaitAsync(token);
            try
            {
                if (!_loadingScreenVisible) return;

                await UniTask.WaitUntil(() => !_waitingForMinLoadingTime, cancellationToken: token);

                if (_progressTween.isAlive) _progressTween.Stop();
                await Tween.Custom(this, _globalProgress, 1f, 0.5f,
                        (loader, x) => loader._globalProgress = x, Ease.OutQuad)
                    .ToUniTask(cancellationToken: token);

                if (_loadingScreenObject != null)
                {
                    Loader.Loader.ReleaseInstance(_loadingScreenObject);
                    _loadingScreenObject = null;
                    _loadingScreenLoadOp = null;
                }

                _globalProgress = 0f;
                _lastGlobalProgress = 0f;
                _loadingScreenVisible = false;
            }
            finally
            {
                _loadingScreenGate.Release();
            }
        }

        #endregion

        #region Private — Internal Operations

        private void AddHandle(SceneOperationWrapper wrapper)
        {
            lock (_handleLock)
                _activeHandles.Add(wrapper);
        }

        private void RemoveHandle(SceneOperationWrapper wrapper)
        {
            lock (_handleLock)
                _activeHandles.Remove(wrapper);
        }

        private SceneOperationWrapper TrackLoadOperation(LoaderOperation<SceneInstance> op, string sceneName)
        {
            var wrapper = new SceneOperationWrapper(op, sceneName, true);
            AddHandle(wrapper);

            op.Progress(p => wrapper.Progress = p);
            op.OnComplete(_ =>
            {
                wrapper.IsDone = true;
                OnSceneOperationComplete(wrapper);
            });

            return wrapper;
        }

        private SceneOperationWrapper TrackUnloadOperation(LoaderOperation op, string sceneName)
        {
            var wrapper = new SceneOperationWrapper(op, sceneName, false);
            AddHandle(wrapper);

            op.OnComplete(() =>
            {
                wrapper.IsDone = true;
                OnSceneOperationComplete(wrapper);
            });

            return wrapper;
        }

        private void OnSceneOperationComplete(SceneOperationWrapper wrapper)
        {
            Log($"Scene operation completed: {wrapper.SceneName} ({(wrapper.IsLoading ? "Loading" : "Unloading")})");
            RemoveHandle(wrapper);

            if (!IsLoading && !IsUnloading)
                HideLoadingScreenAsync(CancellationToken.None).Forget();
        }

        /// <summary>
        /// Removes handles for scenes that were unloaded implicitly by a Single-mode load
        /// (i.e. outside the normal OnComplete → RemoveHandle flow).
        /// </summary>
        private void PruneStaleHandles()
        {
            lock (_handleLock)
            {
                _activeHandles.RemoveAll(wrapper =>
                {
                    if (wrapper.IsDone) return false; // already headed for normal removal, leave it

                    Scene scene = SceneManager.GetSceneByName(wrapper.SceneName);
                    bool stillLoaded = scene.IsValid() && scene.isLoaded;

                    if (!stillLoaded)
                        LogVerbose($"Pruning stale handle for '{wrapper.SceneName}' — " +
                                   "unloaded implicitly by a Single-mode scene load.");

                    return !stillLoaded;
                });
            }
        }

        private async UniTask UpdateGlobalProgressAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                await UniTask.Yield(cancellationToken: token);

                List<SceneOperationWrapper> handles;
                lock (_handleLock)
                    handles = new List<SceneOperationWrapper>(_activeHandles);

                if (handles.Count == 0)
                    break;

                float totalProgress = 0f;
                foreach (var wrapper in handles)
                    totalProgress += wrapper.Progress;

                float nextGlobalProgress = Mathf.Min(totalProgress / handles.Count, 0.9f);

                if (nextGlobalProgress >= _lastGlobalProgress)
                {
                    if (_progressTween.isAlive) _progressTween.Stop();
                    float target = Mathf.Min(nextGlobalProgress, 0.9f);
                    _progressTween = Tween.Custom(this, _globalProgress, target, 1f,
                        (loader, x) =>
                        {
                            loader._globalProgress = x;
                            loader._lastGlobalProgress = loader._globalProgress;
                        }, Ease.OutQuad);
                }
            }
        }

        private async UniTask LoadingWaitingTimeAsync(float remainingTime, CancellationToken token = default)
        {
            if (remainingTime > 0)
                await UniTask.Delay(TimeSpan.FromSeconds(remainingTime), cancellationToken: token);
            _waitingForMinLoadingTime = false;
        }

        #endregion
    }

    // Bridge extensions: convert LoaderOperations into awaitable UniTasks
    public static class LoaderOperationExtensions
    {
        public static async UniTask<T> ToUniTask<T>(this LoaderOperation<T> operation, CancellationToken token = default)
        {
            operation.WithCancellation(token);
            return await operation;
        }

        public static async UniTask ToUniTask(this LoaderOperation operation, CancellationToken token = default)
        {
            operation.WithCancellation(token);
            await operation;
        }
    }

    // Unified scene operation wrapper (handles Loader operations and Unity fallback)
    public class SceneOperationWrapper : IEquatable<SceneOperationWrapper>
    {
        public AsyncOperation AsyncOperation { get; } // Unity fallback
        public LoaderOperation LoaderOperation { get; } // Non‑generic (e.g., unload)
        public LoaderOperation<SceneInstance> LoaderSceneOperation { get; } // Scene load

        public string SceneName { get; }
        public bool IsLoading { get; }

        public float Progress { get; set; }
        public bool IsDone { get; set; }

        // Unity AsyncOperation constructor
        public SceneOperationWrapper(AsyncOperation asyncOperation, string sceneName, bool isLoading)
        {
            AsyncOperation = asyncOperation;
            SceneName = sceneName;
            IsLoading = isLoading;
        }

        // LoaderOperation (non‑generic) constructor
        public SceneOperationWrapper(LoaderOperation loaderOperation, string sceneName, bool isLoading)
        {
            LoaderOperation = loaderOperation;
            SceneName = sceneName;
            IsLoading = isLoading;
        }

        // LoaderOperation<SceneInstance> constructor
        public SceneOperationWrapper(LoaderOperation<SceneInstance> loaderSceneOperation, string sceneName, bool isLoading)
        {
            LoaderSceneOperation = loaderSceneOperation;
            SceneName = sceneName;
            IsLoading = isLoading;
        }

        public bool Equals(SceneOperationWrapper other) => ReferenceEquals(this, other);
        public override bool Equals(object obj) => ReferenceEquals(this, obj);
        public override int GetHashCode() => base.GetHashCode();
    }
}