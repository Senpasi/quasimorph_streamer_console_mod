using MGSC;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.ComponentModel.Design.Serialization;
using UnityEngine;

namespace ConsoleIntegration
{
    public static class EventsProcessor
    {

        /// <summary>
        /// Рекурсивно преобразует JToken в Dictionary<string, object> для удобства работы
        /// </summary>
        private static Dictionary<string, object> ConvertToDict(JToken token)
        {
            if (token is JObject jsonObject)
            {
                var dict = new Dictionary<string, object>();
                foreach (var property in jsonObject.Properties())
                {
                    dict[property.Name] = ConvertToDict(property.Value);
                }
                return dict;
            }
            else if (token is JArray array)
            {
                var list = new List<object>();
                foreach (var item in array)
                {
                    list.Add(ConvertToDict(item));
                }
                return new Dictionary<string, object> { ["array"] = list };
            }
            else
            {
                return token.ToObject<Dictionary<string, object>>();
            }
        }

        public static void OnDungeonUpdateAfterGameLoop(IModContext context, StatusManager statusManager)
        {
            ExecuteDeferredActions(context, statusManager, "deferred_mission_");
        }

        public static void OnSpaceUpdateAfterGameLoop(IModContext context, StatusManager statusManager)
        {
            ExecuteDeferredActions(context, statusManager, "deferred_space_");
        }

        private static void ExecuteDeferredActions(IModContext context, StatusManager statusManager, string prefix)
        {
            var deferredActions = statusManager.GetStatusesByPrefix(prefix);
            foreach (var (key, status) in deferredActions)
            {
                if (status is DeferredActionStatus deferredStatus)
                {
                    try {
                        deferredStatus.InvokeAction(context);
                    }
                    catch (Exception ex)
                    {
                        Plugin.Logger.LogException(ex);
                    }
                    statusManager.RemoveStatus(key);
                }
            }
        }

        public static string ProcessEvent(string jsonString, StatusManager statusManager)
        {
            var log = Plugin.Logger;
            try
            {
                if (string.IsNullOrWhiteSpace(jsonString))
                {
                    return "Missing JSON input.";
                }

                JObject jsonData = JObject.Parse(jsonString);

                if (!jsonData.TryGetValue("event_id", out var eventIdObj) || eventIdObj == null)
                {
                    return $"Missing 'event_id' in event JSON. '{jsonString}'";
                }

                string eventId = eventIdObj.ToString();
                
                string message = null;
                if (jsonData.TryGetValue("name", out var nameObj) && nameObj != null)
                {
                    message = nameObj.ToString();
                }
                else
                {
                    message = $"Запуск события '{eventId}'";
                }

                if (eventId == "custom_event")
                {
                    log.Msg($"Запуск события 'custom_event'");
                    // Здесь можно добавить логику обработки custom_event
                }
                else if (eventId == "rnd_wound")
                {
                    log.Msg($"Нанесение случайной раны активному оперативнику (в бою)");
                    statusManager.EnqueueDeferredAction((IModContext context) => {
                        var creatures = context.State.Get<Creatures>();
                        var player = creatures.Player;
                        var slot = WoundSystem.GetRandomizedSlot(player.CreatureData.WoundSlotMap, new List<string>());
                        var list = new List<string>(Data.DamageTypes.Ids);
                        var woundTypeId = WoundSystem.GetWoundTypeIdByDmgType(list[UnityEngine.Random.Range(0, list.Count)]);
                        WoundSystem.AddWound(slot, woundTypeId, player, WoundCategory.Normal);
                    }, "deferred_mission_");
                    message = "";
                }
                else if (eventId == "cure")
                {
                    log.Msg($"Лечение активного оперативника (в бою)");
                    statusManager.EnqueueDeferredAction((IModContext context) => {
                        var creatures = context.State.Get<Creatures>();
                        Player player = creatures.Player;
                        player.CreatureData.Health.Value = player.CreatureData.Health.MaxValue;
                        UI.Get<DungeonHudScreen>().RefreshHealth();
                    }, "deferred_mission_");
                }
                else if (eventId == "cure_wound")
                {
                    log.Msg($"Исцеление случайной раны активного оперативника (в бою)");
                    statusManager.EnqueueDeferredAction((IModContext context) => {
                        var creatures = context.State.Get<Creatures>();
                        Player player = creatures.Player;
                        var effects = player.CreatureData.EffectsController;

                        var wounds = new List<BodyPartWound>();
                        foreach (BaseEffect effect in effects)
                        {
                            if (effect is BodyPartWound wound_item)
                            {
                                wounds.Add(wound_item);
                            }
                        }
                        if (wounds.Count == 0)
                        {
                            log.Msg("У оперативника нет ран для исцеления.");
                            return;
                        }

                        // 3. Выбираем случайную рану
                        var rndWound = wounds[UnityEngine.Random.Range(0, wounds.Count)];

                        var idsToRemove = new List<int>();
                        rndWound.HealWound(player.CreatureData);
                        foreach (int subWound in rndWound.SubWounds)
                        {
                            idsToRemove.Add(subWound);
                        }
                        idsToRemove.Add(rndWound.ID);

                        foreach (int id in idsToRemove)
                        {
                            effects.Remove(id);
                        }

                        AugmentationSystem.ReapplyBonusEffects(player.CreatureData, rndWound.WoundSlotId);
                        UI.Get<DungeonHudScreen>().RefreshHealth();
                    }, "deferred_mission_");
                }
                else if (eventId == "cure_all_wounds")
                {
                    log.Msg($"Исцеление всех ран активного оперативника (в бою)");
                    statusManager.EnqueueDeferredAction((IModContext context) => {
                        var creatures = context.State.Get<Creatures>();
                        Player player = creatures.Player;
                        var effects = player.CreatureData.EffectsController;

                        var wounds = new List<BodyPartWound>();
                        foreach (BaseEffect effect in effects)
                        {
                            if (effect is BodyPartWound wound)
                            {
                                wounds.Add(wound);
                            }
                        }

                        foreach (var wound in wounds)
                        {
                            var idsToRemove = new List<int>();
                            wound.HealWound(player.CreatureData);
                            foreach (int subWound in wound.SubWounds)
                            {
                                idsToRemove.Add(subWound);
                            }
                            idsToRemove.Add(wound.ID);

                            foreach (int id in idsToRemove)
                            {
                                effects.Remove(id);
                            }
                            AugmentationSystem.ReapplyBonusEffects(player.CreatureData, wound.WoundSlotId);
                        }

                        UI.Get<DungeonHudScreen>().RefreshHealth();
                    }, "deferred_mission_");
                }
                else if (eventId == "food")
                {
                    log.Msg($"Восстановление калорий активного оперативника (в бою)");
                    statusManager.EnqueueDeferredAction((IModContext context) => {
                        var creatures = context.State.Get<Creatures>();
                        Player player = creatures.Player;
                        player.CreatureData.Starvation.Restore(player.CreatureData.Starvation.MaxLevel);
                    }, "deferred_mission_");
                }
                else if (eventId == "spawn_items")
                {
                    if (!jsonData.TryGetValue("items", out var itemsObj) || itemsObj == null || itemsObj is JArray == false)
                    {
                        return $"Missing or invalid 'items' array in event JSON. '{jsonString}'";
                    }

                    JArray itemsArray = (JArray)itemsObj;
                    
                    foreach (var itemData in itemsArray)
                    {
                        if (itemData is JObject itemObject)
                        {
                            if (!itemObject.TryGetValue("id", out var idObj) || idObj == null)
                            {
                                log.Warning($"Skipping item in 'items' array due to missing 'id'.");
                                continue;
                            }
                            string itemId = idObj.ToString();

                            int count = 1;
                            if (itemObject.TryGetValue("count", out var countObj) && countObj != null)
                            {
                                if (int.TryParse(countObj.ToString(), out int parsedCount))
                                {
                                    count = Math.Max(1, parsedCount);
                                }
                                else
                                {
                                    log.Warning($"Invalid count for item '{itemId}', defaulting to 1.");
                                    count = 1;
                                }
                            }

                            log.Msg($"Спавн предметов (в бою) {itemId} x {count}");

                            string currentItemId = itemId;
                            int currentCount = count;

                            statusManager.EnqueueDeferredAction((IModContext context) => {
                                var creatures = context.State.Get<Creatures>();
                                var itemsOnFloor = context.State.Get<ItemsOnFloor>();
                                var mapGrid = context.State.Get<MapGrid>();
                                Player player = creatures.Player;
                                CellPosition playerPos = player.CreatureData.Position;

                                BasePickupItem item = SingletonMonoBehaviour<ItemFactory>.Instance.CreateForInventory(currentItemId, randomizeConditionAndCapacity: true);
                                if (item == null)
                                {
                                    log.Warning($"Не удалось создать предмет '{currentItemId}'.");
                                    return;
                                }
                                if (currentCount > item.MaxStack) currentCount = item.MaxStack;
                                item.StackCount = (short)currentCount;

                                ItemOnFloorSystem.SpawnItem(itemsOnFloor, mapGrid, item, playerPos);
                            }, "deferred_mission_");
                        }
                        else
                        {
                            log.Warning($"Item in 'items' array is not a valid object.");
                        }
                    }
                    message = "";
                }
                else
                {
                    log.Warning($"Unknown event received: {eventId}");
                    return "Unknown event received: " + eventId;
                }

                return message;
            }
            catch (Exception ex)
            {
                log.LogException(ex);
                return $"Failed to parse event JSON. Error: {ex.Message}\nStackTrace: {ex.StackTrace}";
            }
        }
    }
}
