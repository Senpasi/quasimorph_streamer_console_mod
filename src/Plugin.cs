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
            connector.OnMessageReceived += OnConsoleMessage;
            connector.Start();
            new Harmony("Senpasi_" + ConfigDirectories.ModAssemblyName).PatchAll();

            Application.quitting += () =>
            {
                connector?.Dispose();
                connector = null;
            };
        }
        private static void OnConsoleMessage(string yaml)
        {
            string response = EventsProcessor.ProcessEvent(yaml, statusManager);
            connector.SendResponse(response);
        }

        [Hook(ModHookType.DungeonUpdateAfterGameLoop)]
        public static void OnDungeonUpdateAfterGameLoop(IModContext context)
        {
            statusManager.Update(1f / 60f);
            EventsProcessor.OnDungeonUpdateAfterGameLoop(context, statusManager);
        }

        [Hook(ModHookType.SpaceUpdateAfterGameLoop)]
        public static void OnSpaceUpdateAfterGameLoop(IModContext context)
        {
            statusManager.Update(1f / 60f);
            EventsProcessor.OnSpaceUpdateAfterGameLoop(context, statusManager);
        }

    }
}
