using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using HarmonyLib;
using MGSC;
using UnityEngine;

namespace ConsoleIntegration
{
    public static class Plugin
    {

        public static ConfigDirectories ConfigDirectories = new ConfigDirectories();

        public static ModConfig Config { get; private set; }

        public static Logger Logger = new Logger();
        public static ConsoleConnector connector;
        public static StatusManager statusManager;
        public static State gameState;

        
        [Hook(ModHookType.AfterBootstrap)]
        public static void OnAfterBootstrap(IModContext context)
        {
            gameState = context.State;
        }

        [Hook(ModHookType.AfterConfigsLoaded)]
        public static void AfterConfig(IModContext context)
        {
            Directory.CreateDirectory(ConfigDirectories.ModPersistenceFolder);

            Config = ModConfig.LoadConfig(ConfigDirectories.ConfigPath);

            statusManager = new StatusManager();
            connector = new ConsoleConnector(logger: Logger);
            connector.Start();
            new Harmony("Senpasi_" + ConfigDirectories.ModAssemblyName).PatchAll();

            Application.quitting += () =>
            {
                connector?.Dispose();
                connector = null;
            };
        }

        /// <summary>
        /// Максимум событий, разбираемых за один кадр, чтобы всплеск сообщений не мог подвесить main-поток.
        /// </summary>
        private const int MAX_EVENTS_PER_UPDATE = 16;

        /// <summary>
        /// Достаёт накопленные пайп-тредом сообщения
        /// и выполняет их обработку (EventsProcessor.ProcessEvent + SendResponse) в главном потоке.
        /// </summary>
        private static void PumpIncomingEvents()
        {
            if (connector == null || statusManager == null) return;

            int processed = 0;
            while (processed < MAX_EVENTS_PER_UPDATE && connector.TryReceiveMessage(out string message))
            {
                processed++;
                string response;
                try
                {
                    Logger.Msg($"Received: {message}");
                    response = EventsProcessor.ProcessEvent(message, statusManager);
                }
                catch (Exception ex)
                {
                    Logger.LogException(ex);
                    response = $"Failed to process event. Error: {ex.Message}";
                }

                connector.SendResponse(response);
            }
        }

        [Hook(ModHookType.DungeonUpdateAfterGameLoop)]
        public static void OnDungeonUpdateAfterGameLoop(IModContext context)
        {
            PumpIncomingEvents();
            statusManager.Update(1f / 60f);
            EventsProcessor.OnDungeonUpdateAfterGameLoop(context, statusManager);
        }

        [Hook(ModHookType.SpaceUpdateAfterGameLoop)]
        public static void OnSpaceUpdateAfterGameLoop(IModContext context)
        {
            PumpIncomingEvents();
            statusManager.Update(1f / 60f);
            EventsProcessor.OnSpaceUpdateAfterGameLoop(context, statusManager);
        }

    }
}
