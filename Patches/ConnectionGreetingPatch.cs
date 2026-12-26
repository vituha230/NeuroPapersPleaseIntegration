using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using NeuroSdk.Websocket;
using UnityEngine;

namespace PapersPleaseIntegration.Patches
{
    internal static class ConnectionGreetingPatch
    {
        private const string Greeting =
            "You are playing Papers Please as a border-checkpoint inspector";

        private static readonly object SocketLock = new();
        private static readonly HashSet<NativeWebSocket.WebSocket> SubscribedSockets = new();

        [HarmonyPatch(typeof(NativeWebSocket.WebSocket), "Connect")]
        [HarmonyPrefix]
        private static void TrackConnect(NativeWebSocket.WebSocket __instance)
        {
            if (__instance == null)
                return;

            lock (SocketLock)
            {
                if (!SubscribedSockets.Add(__instance))
                    return;

                // WebSocket is a managed SDK type, so this is a normal C#
                // event rather than the IL2CPP UnityEvent used by the SDK.
                __instance.OnOpen += OnSocketOpen;
            }
        }

        private static void OnSocketOpen()
        {
            try
            {
                // NativeWebSocket invokes OnOpen on a background thread. Use
                // the same coroutine handoff as the SDK's own OnOpen callback
                // so the context is queued on Unity's main thread.
                var connection = WebsocketConnection.Instance;
                if (connection == null)
                {
                    Plugin.Log.LogWarning("Connection greeting could not be queued: websocket connection is unavailable.");
                    return;
                }

                connection.StartCoroutine(GreetRoutine());
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Connection greeting handler failed: {ex}");
            }
        }

        private static IEnumerator GreetRoutine()
        {
            yield return null;

            try
            {
                NeuroContext.Support(Greeting, false);
                Plugin.Log.LogInfo("Connection greeting queued.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not queue connection greeting: {ex}");
            }
        }
    }
}
