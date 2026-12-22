#if NETFRAMEWORK
using System;
using BeatRelay.BeatSaber;
using BeatRelay.Config;
using BeatRelay.UI;
using HarmonyLib;
using HMUI;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace BeatRelay.ModMenu;

internal sealed class PositionPreview : MonoBehaviour
{
    private SizePreviewPress? sizePress;
    private Button? button;
    private BeatSaberRuntimeCoordinator? runtime;
    private OverlayCustomizerPreviewContext? context;
    private OverlayConfig? config;
    private AsyncOperationHandle<SceneInstance> handle;
    private FirstEnvironment? environment;
    private PreviewBackdropFade? fade;
    private MenuEnvironmentManager? backdrop;
    private MenuEnvironmentManager.MenuEnvironmentType previousBackdrop;
    private Scene menu;
    private bool running;
    private bool stageVisible;
    private int readyFrame;
    private float loadDeadline;
    private float selectionTime;
    private string? preset;
    private Pose from, destination;

    public void Bind(SimpleTextDropdown? dropdown, RangeValuesTextSlider? size, BeatSaberRuntimeCoordinator coordinator,
        OverlayConfig settings, OverlayCustomizerPreviewContext preview)
    {
        if (button != null) button.onClick.RemoveListener(Open);
        if (context != preview) Close();
        runtime = coordinator;
        config = settings;
        context = preview;
        // HMUI disables this specific button for the lifetime of the modal,
        // including selection, clicking the blocker and controller dismissal.
        button = dropdown == null ? null :
            AccessTools.Field(typeof(DropdownWithTableView), "_button")?.GetValue(dropdown) as Button;
        if (button != null) button.onClick.AddListener(Open);
        if (size != null)
        {
            sizePress = size.GetComponent<SizePreviewPress>() ?? size.gameObject.AddComponent<SizePreviewPress>();
            sizePress.Placement = preview.Placement;
        }
    }

    private void Open() => context?.Placement.Begin();

    private void StartPreview()
    {
        running = true;
        if (handle.IsValid()) return;
        menu = SceneManager.GetActiveScene();
        if (SceneManager.GetSceneByName(FirstEnvironment.Key).IsValid())
        {
            // A scene owned by the game or another mod is never ours to modify.
            Finish();
            return;
        }

        try
        {
            loadDeadline = Time.unscaledTime + 8f;
            handle = Addressables.LoadSceneAsync(FirstEnvironment.Key, LoadSceneMode.Additive, true);
            handle.Completed += Loaded;
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Loaded(AsyncOperationHandle<SceneInstance> result)
    {
        try
        {
            if (!result.Equals(handle)) return;
            if (!running || !isActiveAndEnabled || SceneManager.GetActiveScene() != menu)
            {
                Close();
                return;
            }
            if (result.Status != AsyncOperationStatus.Succeeded)
                throw result.OperationException ?? new InvalidOperationException("Cannot load The First.");

            environment = new FirstEnvironment(result.Result.Scene);
            fade = new PreviewBackdropFade(result.Result.Scene);
            // Deferred destruction of the gameplay components must finish
            // before the presentation hierarchy is ever activated.
            readyFrame = Time.frameCount + 1;
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Update()
    {
        if (context == null || config == null) return;
        var motion = context.Placement;
        try
        {
            if (!running && motion.Requested) StartPreview();
            if (!running) return;
            if (SceneManager.GetActiveScene() != menu)
            {
                Close();
                return;
            }
            // Cancel a pending entrance without flashing the stage on a cold load.
            if (!motion.Requested && motion.Finished)
            {
                Finish();
                return;
            }
            if (environment == null)
            {
                if (Time.unscaledTime >= loadDeadline) Fail(new TimeoutException("Loading The First timed out."));
                return;
            }
            if (Time.frameCount < readyFrame) return;

            var current = config.PositionPreset;
            if (current != preset)
            {
                var target = environment.Position(current);
                from = preset == null ? target : SelectedPose();
                destination = target;
                preset = current;
                selectionTime = Time.unscaledTime;
                motion.ExtendIfActive();
            }

            var dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);
            var dropdownOpen = button != null && button.gameObject.activeInHierarchy && !button.enabled;
            motion.Advance(dropdownOpen || (sizePress != null && sizePress.Pressed), dt);
            fade?.SetOpacity(motion.BackdropOpacity);
            if (motion.ShowingStage != stageVisible)
            {
                if (motion.ShowingStage) ShowStage(context);
                else HideStage();
            }

            if (stageVisible) environment.SetReveal(motion, context);

            runtime?.SetPositionPreview(Blend(InGameOverlayRenderer.CloseupPose, SelectedPose(), motion.Travel));
            if (motion.Finished) Finish();
        }
        catch (Exception ex) { Fail(ex); }
    }

    private Pose SelectedPose() =>
        Blend(from, destination, PositionPreviewMotion.Exponential((Time.unscaledTime - selectionTime) / PositionPreviewMotion.SelectionDuration));

    private static Pose Blend(Pose start, Pose end, float t) => new(
        Vector3.Lerp(start.position, end.position, t), Quaternion.Slerp(start.rotation, end.rotation, t));

    private void ShowStage(OverlayCustomizerPreviewContext preview)
    {
        backdrop = FindFirstObjectByType<MenuEnvironmentManager>();
        stageVisible = true;
        if (backdrop != null && AccessTools.Field(typeof(MenuEnvironmentManager), "_prevMenuEnvironmentType")
                ?.GetValue(backdrop) is MenuEnvironmentManager.MenuEnvironmentType previous)
        {
            previousBackdrop = previous;
            backdrop.ShowEnvironmentType(MenuEnvironmentManager.MenuEnvironmentType.None);
        }
        else backdrop = null;

        environment!.Show(preview);
    }

    private void HideStage()
    {
        stageVisible = false;
        environment?.Hide();
        if (backdrop != null && AccessTools.Field(typeof(MenuEnvironmentManager), "_prevMenuEnvironmentType")
                ?.GetValue(backdrop) is MenuEnvironmentManager.MenuEnvironmentType.None)
            backdrop.ShowEnvironmentType(previousBackdrop);
        backdrop = null;
    }

    private void Finish()
    {
        running = false;
        context?.Placement.Reset();
        fade?.SetOpacity(0f);
        runtime?.SetPositionPreview(null);
        if (stageVisible) HideStage();
        preset = null;
    }

    public void Close()
    {
        Finish();
        if (sizePress != null) sizePress.Cancel();
        fade?.Dispose();
        fade = null;
        environment = null;
        var owned = handle;
        handle = default;
        if (!owned.IsValid()) return;
        owned.Completed -= Loaded;
        if (owned.IsDone) Release(owned);
        else owned.Completed += Release;
    }

    private static void Release(AsyncOperationHandle<SceneInstance> operation)
    {
        if (!operation.IsValid()) return;
        if (operation.Status == AsyncOperationStatus.Succeeded && operation.Result.Scene.isLoaded)
            Addressables.UnloadSceneAsync(operation);
        else Addressables.Release(operation);
    }

    private void Fail(Exception error)
    {
        Debug.LogWarning("[BeatRelay] Position preview stopped: " + error);
        Close();
    }

    private void OnDisable() => Close();

    private void OnDestroy()
    {
        if (button != null) button.onClick.RemoveListener(Open);
        Close();
    }
}
#endif
