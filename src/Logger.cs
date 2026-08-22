using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

namespace ConsoleIntegration
{
    /// <summary>
    /// A Unity Debug Logger that includes the assembly name.
    /// Makes finding the mod that created the log entry easy to find.
    /// Calls the Unity.Debug functions that match the function names.
    /// </summary>
    public class Logger : IConsoleLogger
    {

        /// <summary>
        /// The identifier to include at the start of every line.
        /// If not set, defaults to this assembly's name.
        /// </summary>
        public string LogPrefix { get; set; }

        public Logger(string logPrefix = "")
        {
            if (string.IsNullOrEmpty(logPrefix))
            {
                logPrefix = Assembly.GetExecutingAssembly().GetName().Name;
            }

            LogPrefix = logPrefix;
        }

        public void LogException(Exception ex)
        {
            Debug.LogError($"[{LogPrefix}] Exception Logged:");
            Debug.LogException(ex);
        }
        public void Msg(string msg)
        {
            Debug.Log($"[{LogPrefix}] {msg}");
        }
        public void Warning(string msg)
        {
            Debug.LogWarning($"[{LogPrefix}] {msg}");
        }
        public void Error(string msg)
        {
            Debug.LogError($"[{LogPrefix}] {msg}");
        }
    }
}
