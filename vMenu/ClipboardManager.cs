using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using CitizenFX.Core;

using Newtonsoft.Json;

using static CitizenFX.Core.Native.API;
using static vMenuShared.ConfigManager;

namespace vMenuClient
{
    public class ClipboardManager : BaseScript
    {
        private enum ClipboardCopyMode
        {
            NuiAutomatic,
            DuiAutomatic,
            NuiManual,
        }

        private static bool ClipboardResourceStopping = false;
        private static bool ClipboardCopyInProgress = false;
        // Advances from automatic NUI copy -> automatic DUI copy -> manual NUI button fallback as methods fail.
        private static ClipboardCopyMode ClipboardMode = ClipboardCopyMode.NuiAutomatic;
        private static bool EnableClipboardDuiFallback = !GetSettingsBool(Setting.vmenu_disable_clipboard_dui_fallback);
        private static bool EnableClipboardNuiButtonFallback = !GetSettingsBool(Setting.vmenu_disable_clipboard_nui_button_fallback);
        private static int ClipboardRequestId = 0;

        private static readonly ClipboardNuiCopier nuiCopier = new ClipboardNuiCopier();
        private static readonly ClipboardDuiCopier duiCopier = new ClipboardDuiCopier();

        public ClipboardManager()
        {
            EventHandlers.Add("onClientResourceStop", new Action<string>(resourceName =>
            {
                if (resourceName == GetCurrentResourceName())
                {
                    CancelClipboardRequests();
                }
            }));

            RegisterNuiCallbackType("copyToClipboardCallback");
        }

        private static bool TryGetClipboardRequestId(IDictionary<string, object> data, out int requestId)
        {
            requestId = 0;
            return data != null
                && data.TryGetValue("requestId", out var value)
                && int.TryParse(Convert.ToString(value), out requestId);
        }

        [EventHandler("__cfx_nui:copyToClipboardCallback")]
        internal void CopyToClipboardCallback(IDictionary<string, object> data, CallbackDelegate cb)
        {
            if (TryGetClipboardRequestId(data, out var requestId)
                && data.TryGetValue("stage", out var stageValue)
                && data.TryGetValue("sender", out var senderValue))
            {
                var stage = Convert.ToString(stageValue);
                var sender = Convert.ToString(senderValue);
                var successful = false;
                if (data.TryGetValue("success", out var successValue))
                {
                    bool.TryParse(Convert.ToString(successValue), out successful);
                }

                var details = data.TryGetValue("details", out var detailsValue)
                    ? Convert.ToString(detailsValue)
                    : null;

                // "result" is the only stage both pages send; "ready"/"armed" only come from the DUI page.
                switch (stage)
                {
                    case "result" when sender == "nui":
                        nuiCopier.HandleResult(requestId, successful);
                        break;
                    case "result" when sender == "dui":
                        duiCopier.HandleResult(requestId, successful, details);
                        break;
                    case "ready" when sender == "dui":
                        duiCopier.HandleReady();
                        break;
                    case "armed" when sender == "dui":
                        duiCopier.HandleArmed(requestId);
                        break;
                    default:
                        Debug.WriteLine("^1[vMenu] [ERROR]^7 Received malformed clipboard callback.");
                        break;
                }
            }
            else
            {
                Debug.WriteLine("^1[vMenu] [ERROR]^7 Received malformed clipboard callback.");
            }

            cb(new { });
        }

        private static void CancelClipboardRequests()
        {
            ClipboardResourceStopping = true;
            nuiCopier.Cancel();
            duiCopier.Cancel();
        }

        private sealed class ClipboardNuiCopier
        {
            // Automatic copies settle in the NUI page within well under a second when it works.
            private const int AutomaticTimeoutMs = 3000;
            // The button prompt in main.html auto-fails after 10s of inactivity; allow 1s of
            // headroom for its result to arrive.
            private const int ButtonTimeoutMs = 11000;

            private int requestId;
            private bool focusHeld;
            private TaskCompletionSource<bool> response;

            // Returns null when the signal did not complete within the timeout.
            private static async Task<bool?> WaitForSignal(Task<bool> signal, int timeoutMs)
            {
                var completed = await Task.WhenAny(signal, CommonFunctions.Delay(timeoutMs));
                if (completed != signal)
                {
                    return null;
                }

                return await signal;
            }

            public async Task<bool?> CopyAsync(string text, bool useButtonFallback)
            {
                if (ClipboardResourceStopping)
                {
                    return false;
                }

                requestId = ++ClipboardRequestId;
                response = new TaskCompletionSource<bool>();

                try
                {
                    focusHeld = true;
                    SetNuiFocus(true, useButtonFallback);
                    SendNuiMessage(JsonConvert.SerializeObject(new
                    {
                        type = "copyToClipboard",
                        text = text,
                        requestId = requestId,
                        useButtonFallback = useButtonFallback
                    }));

                    var timeoutMs = useButtonFallback ? ButtonTimeoutMs : AutomaticTimeoutMs;
                    var result = await WaitForSignal(response.Task, timeoutMs);
                    if (result == null)
                    {
                        Debug.WriteLine($"^3[vMenu] [WARNING]^7 NUI clipboard attempt {requestId} did not respond.");
                    }
                    return result;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"^1[vMenu] [ERROR]^7 NUI clipboard attempt {requestId} failed: {ex}");
                    return false;
                }
                finally
                {
                    Unfocus();
                    response = null;
                }
            }

            public void HandleResult(int id, bool successful)
            {
                // Callbacks can arrive late, after this request timed out or a newer request started;
                // never let a stale result complete a different request's pending response.
                if (response != null && requestId == id)
                {
                    Unfocus();
                    response.TrySetResult(successful);
                }
            }

            public void Cancel()
            {
                Unfocus();
                // Complete (rather than just drop) a pending response so an in-flight CopyAsync wakes up.
                response?.TrySetResult(false);
                response = null;
            }

            private void Unfocus()
            {
                if (focusHeld)
                {
                    SetNuiFocus(false, false);
                    focusHeld = false;
                }
            }
        }

        private sealed class ClipboardDuiCopier
        {
            private const int LoadTimeoutMs = 5000;
            private const int CallbackTimeoutMs = 3000;
            private const int Width = 4;
            private const int Height = 4;

            private int requestId;
            private TaskCompletionSource<bool> armed;
            private TaskCompletionSource<bool> result;

            private long duiObject = 0;
            private TaskCompletionSource<bool> duiReady;

            public void HandleReady()
            {
                // The page sends "ready" once on load; it isn't tied to a specific copy request.
                duiReady?.TrySetResult(true);
            }

            public void HandleArmed(int id)
            {
                // Ignore stale callbacks from previous (e.g. already timed out) requests; armed is
                // null whenever no copy is currently waiting for one.
                if (requestId == id && armed != null)
                {
                    armed.TrySetResult(true);
                }
            }

            public void HandleResult(int id, bool successful, string details)
            {
                // Ignore stale callbacks from previous (e.g. already timed out) requests; result is
                // null whenever no copy is currently waiting for one.
                if (requestId == id && result != null)
                {
                    if (!successful && !string.IsNullOrEmpty(details))
                    {
                        Debug.WriteLine($"^1[vMenu] [ERROR]^7 DUI clipboard copy failed: {details}");
                    }
                    result.TrySetResult(successful);
                }
            }

            public void Cancel()
            {
                // Complete (rather than just drop) pending signals so an in-flight CopyAsync wakes up.
                duiReady?.TrySetResult(false);
                armed?.TrySetResult(false);
                result?.TrySetResult(false);

                Destroy();
            }

            private void Destroy()
            {
                if (duiObject != 0)
                {
                    DestroyDui(duiObject);
                    duiObject = 0;
                }
                duiReady = null;
            }

            // Polls until the condition is met; returns false when it still isn't met after the
            // timeout, the DUI was destroyed, or the resource started stopping.
            private async Task<bool> WaitForCondition(Func<bool> condition, int timeoutMs)
            {
                var startedAt = GetGameTimer();
                while (!condition()
                    && duiObject != 0
                    && !ClipboardResourceStopping
                    && GetGameTimer() - startedAt < timeoutMs)
                {
                    await CommonFunctions.Delay(0);
                }

                return condition();
            }

            // Returns null when the signal did not complete before the timeout, the DUI was
            // destroyed, or the resource started stopping.
            private async Task<bool?> WaitForSignal(Task<bool> signal, int timeoutMs)
            {
                return await WaitForCondition(() => signal.IsCompleted, timeoutMs)
                    ? await signal
                    : null;
            }

            private async Task<bool> EnsureReady()
            {
                if (duiObject != 0 && duiReady?.Task is { IsCompleted: true, Result: true })
                {
                    return true;
                }

                Destroy();

                duiReady = new TaskCompletionSource<bool>();
                var resourceName = GetCurrentResourceName();
                var duiUrl = $"https://cfx-nui-{resourceName}/clipboard.html?resource={Uri.EscapeDataString(resourceName)}";
                duiObject = CreateDui(duiUrl, Width, Height);
                if (duiObject == 0)
                {
                    Debug.WriteLine($"^1[vMenu] [ERROR]^7 [clipboard {requestId}] CreateDui returned an empty handle.");
                    Destroy();
                    return false;
                }

                // The lambda re-checks duiObject because WaitForCondition also evaluates it after
                // the handle was zeroed by Cancel -> Destroy.
                var isAvailable = await WaitForCondition(() => duiObject != 0 && IsDuiAvailable(duiObject), LoadTimeoutMs);

                if (ClipboardResourceStopping || duiObject == 0)
                {
                    // Aborted (resource stopping / DUI destroyed), not a load failure worth logging.
                    Destroy();
                    return false;
                }

                if (!isAvailable)
                {
                    Debug.WriteLine($"^1[vMenu] [ERROR]^7 [clipboard {requestId}] DUI did not become available within {LoadTimeoutMs}ms.");
                    Destroy();
                    return false;
                }

                var ready = await WaitForSignal(duiReady.Task, CallbackTimeoutMs);
                if (ready != true)
                {
                    // null means the callback never arrived; false means the request was cancelled.
                    if (ready == null)
                    {
                        Debug.WriteLine($"^1[vMenu] [ERROR]^7 [clipboard {requestId}] timed out waiting for DUI ready callback.");
                    }
                    Destroy();
                    return false;
                }

                return true;
            }

            public async Task<bool> CopyAsync(string text)
            {
                if (ClipboardResourceStopping)
                {
                    return false;
                }

                requestId = ++ClipboardRequestId;
                armed = new TaskCompletionSource<bool>();
                result = new TaskCompletionSource<bool>();

                try
                {
                    if (!await EnsureReady())
                    {
                        return false;
                    }

                    SendDuiMessage(duiObject, JsonConvert.SerializeObject(new
                    {
                        type = "copyToClipboard",
                        requestId = requestId,
                        text = text
                    }));

                    var isArmed = await WaitForSignal(armed.Task, CallbackTimeoutMs);
                    if (isArmed != true)
                    {
                        // null means the callback never arrived; false means the request was cancelled.
                        if (isArmed == null)
                        {
                            Debug.WriteLine($"^1[vMenu] [ERROR]^7 [clipboard {requestId}] timed out waiting for DUI armed callback; mouse input was not sent.");
                        }
                        return false;
                    }

                    // The resource can stop (Cancel -> Destroy) while these delays yield, zeroing the handle.
                    await CommonFunctions.Delay(1);
                    if (duiObject == 0)
                    {
                        return false;
                    }

                    SendDuiMouseMove(duiObject, Width / 2, Height / 2);
                    await CommonFunctions.Delay(1);
                    if (duiObject == 0)
                    {
                        return false;
                    }

                    SendDuiMouseDown(duiObject, "left");
                    await CommonFunctions.Delay(1);
                    if (duiObject != 0)
                    {
                        SendDuiMouseUp(duiObject, "left");
                    }

                    var duiResult = await WaitForSignal(result.Task, CallbackTimeoutMs);
                    if (duiResult == null)
                    {
                        Debug.WriteLine($"^1[vMenu] [ERROR]^7 [clipboard {requestId}] timed out waiting for DUI result callback.");
                    }

                    // Treat a copy that completed while the resource was stopping as failed.
                    return duiResult == true && !ClipboardResourceStopping;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"^1[vMenu] [ERROR]^7 DUI clipboard copy failed: {ex}");
                    return false;
                }
                finally
                {
                    armed = null;
                    result = null;
                }
            }
        }

        private static void LogClipboardFailure(string text)
        {
            Debug.WriteLine(
                "^1[vMenu] [ERROR]^7 Clipboard copy failed; dumping text to console/log instead:\n"
                + "==================================================\n"
                + text
                + "\n==================================================");
        }

        public static async Task<bool> CopyToClipboard(string text)
        {
            while (ClipboardCopyInProgress && !ClipboardResourceStopping)
            {
                await CommonFunctions.Delay(100);
            }

            if (ClipboardResourceStopping)
            {
                return false;
            }

            ClipboardCopyInProgress = true;
            var copied = false;

            // Returns true when the attempt copied the text; false means it failed and the next
            // fallback method (if any) should be tried.
            bool ProcessResult(bool? result)
            {
                if (result == true)
                {
                    copied = true;
                    return true;
                }

                return false;
            }

            try
            {
                if (ClipboardMode == ClipboardCopyMode.NuiAutomatic)
                {
                    if (ProcessResult(await nuiCopier.CopyAsync(text, false)))
                    {
                        return true;
                    }

                    ClipboardMode = ClipboardCopyMode.DuiAutomatic;
                }

                if (ClipboardMode == ClipboardCopyMode.DuiAutomatic)
                {
                    if (EnableClipboardDuiFallback
                        && ProcessResult(await duiCopier.CopyAsync(text)))
                    {
                        return true;
                    }

                    ClipboardMode = ClipboardCopyMode.NuiManual;
                }

                if (EnableClipboardNuiButtonFallback
                    && ProcessResult(await nuiCopier.CopyAsync(text, true)))
                {
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"^1[vMenu] [ERROR]^7 Clipboard copy failed: {ex}");
                return false;
            }
            finally
            {
                // No point in reporting the outcome when the resource is already stopping.
                if (!ClipboardResourceStopping)
                {
                    if (copied)
                    {
                        Debug.WriteLine("^5[vMenu] [INFO]^7 Text copied to clipboard.");
                    }
                    else
                    {
                        LogClipboardFailure(text);
                    }
                }

                ClipboardCopyInProgress = false;
            }
        }
    }
}
