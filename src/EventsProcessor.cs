using MGSC;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.ComponentModel.Design.Serialization;
using System.Reflection;
using UnityEngine;

namespace ConsoleIntegration
{
    public static class EventsProcessor
    {

        /// <summary>
        /// Логирует предупреждение и одновременно дублирует его в стрим-консоль.
        /// </summary>
        private static void Warn(string msg)
        {
            Plugin.Logger.Warning(msg);
            Plugin.connector?.SendResponse("⚠ " + msg);
        }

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

        /// <summary>
        /// Вызывает статический метод по имени, подбирая перегрузку под переданные аргументы
        /// и подставляя значения по умолчанию для остальных параметров.
        /// Это позволяет вызывать методы, чьи сигнатуры (число опциональных параметров)
        /// различаются между версиями игры, из одного и того же DLL.
        /// </summary>
        private static bool TryInvokeStatic(Type type, string methodName, object[] args, out object result)
        {
            result = null;
            MethodInfo target = null;

            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name != methodName) continue;

                var ps = m.GetParameters();
                if (ps.Length < args.Length) continue;

                bool argsOk = true;
                for (int i = 0; i < args.Length; i++)
                {
                    var pt = ps[i].ParameterType;
                    if (args[i] == null)
                    {
                        // null допустим только для ссылочных типов
                        if (pt.IsValueType && Nullable.GetUnderlyingType(pt) == null)
                        {
                            argsOk = false; break;
                        }
                        continue;
                    }
                    if (!pt.IsInstanceOfType(args[i]))
                    {
                        argsOk = false; break;
                    }
                }
                if (!argsOk) continue;

                // Все «хвостовые» параметры, для которых мы не передали значение, обязаны иметь default
                bool tailHasDefaults = true;
                for (int i = args.Length; i < ps.Length; i++)
                {
                    if (!ps[i].HasDefaultValue) { tailHasDefaults = false; break; }
                }
                if (!tailHasDefaults) continue;

                target = m;
                break;
            }

            if (target == null) return false;

            var tp = target.GetParameters();
            var full = new object[tp.Length];
            for (int i = 0; i < tp.Length; i++)
            {
                full[i] = i < args.Length
                    ? args[i]
                    : (tp[i].HasDefaultValue ? tp[i].DefaultValue : null);
            }

            result = target.Invoke(null, full);
            return true;
        }

        /// <summary>
        /// Преобразует направление в сторону света по-русски (в дательном падеже, для "к ...").
        /// Соответствие осей: X = запад/восток, Y = юг/север.
        /// </summary>
        private static string DirectionToCompassRu(Direction dir)
        {
            switch (dir)
            {
                case Direction.Up: return "северу";
                case Direction.Down: return "югу";
                case Direction.Left: return "западу";
                case Direction.Right: return "востоку";
                case Direction.LeftUp: return "северо-западу";
                case Direction.RightUp: return "северо-востоку";
                case Direction.LeftDown: return "юго-западу";
                case Direction.RightDown: return "юго-востоку";
                default: return "вам";
            }
        }

        private static readonly FieldInfo _locDictField =
            typeof(Localization).GetField("currentDict", BindingFlags.NonPublic | BindingFlags.Instance);

        /// <summary>
        /// Подбирает LocalizationId так, чтобы ключ "monster.&lt;id&gt;.name" реально существовал.
        /// Сканирует загруженный словарь локализации по префиксу "monster.&lt;mobClassId&gt;" и подбирает
        /// faction-specific ключ, предпочитая вариант с нужным полом.
        /// </summary>
        private static void FixMonsterLocalizationId(CreatureData cd)
        {
            if (cd == null || _locDictField == null) return;

            var dict = _locDictField.GetValue(Singleton<Localization>.Instance) as Dictionary<string, string>;
            if (dict == null) return;

            string mob = cd.MobClassId;
            string genderSuffix = (cd.Gender == Gender.None)
                ? string.Empty
                : ("_" + cd.Gender.ToString().ToLowerInvariant());

            // 1) Уже валидный — ничего не делаем.
            if (dict.ContainsKey("monster." + cd.LocalizationId + ".name")) return;

            // 2) Точный faction-specific + пол, затем любой faction-specific.
            string prefix = "monster." + mob + "_";
            string anyFactionFallback = null;
            foreach (var key in dict.Keys)
            {
                if (!key.StartsWith(prefix) || !key.EndsWith(".name")) continue;

                // id = между "monster." и ".name", должно начинаться с "<mob>_"
                string id = key.Substring("monster.".Length, key.Length - "monster.".Length - ".name".Length);
                if (!id.StartsWith(mob + "_")) continue;

                string rest = id.Substring(mob.Length + 1); // "<faction>[_<gender>]"
                if (genderSuffix.Length > 0 && rest.EndsWith(genderSuffix))
                {
                    cd.LocalizationId = id;
                    Plugin.Logger.Msg($"Подобран ключ '{key}' -> LocalizationId='{id}' для '{mob}'");
                    return;
                }
                anyFactionFallback ??= id;
            }

            // 3) Faction-agnostic варианты.
            if (dict.ContainsKey("monster." + mob + ".name")) { cd.LocalizationId = mob; return; }
            if (genderSuffix.Length > 0 && dict.ContainsKey("monster." + mob + genderSuffix + ".name"))
            { cd.LocalizationId = mob + genderSuffix; return; }

            // 4) Любой faction-specific ключ (другой пол) — лучше, чем сырой тег.
            if (anyFactionFallback != null)
            {
                cd.LocalizationId = anyFactionFallback;
                Plugin.Logger.Msg($"Подобран (пол не совпал) LocalizationId='{anyFactionFallback}' для '{mob}'");
                return;
            }

            // 5) Ключа нет нигде — это пробел локализации того мода, что определяет моба; чиним не здесь.
            Plugin.Logger.Warning($"Нет ни одного перевода для '{mob}' (пол='{cd.Gender}'). Журнал покажет сырой ключ.");
        }

        /// <summary>
        /// Обертка для рандомизации массива (items/units).
        /// Возвращает новый JArray-накопитель, в котором:
        ///  - узлы с полем "choose" разрешаются в один случайный дочерний элемент (с учетом weight);
        ///  - узлы с полем "bonus" раскрываются во все дочерние элементы;
        ///  - обычные узлы добавляются как есть.
        /// </summary>
        private static JArray RandomizeArray(JArray source)
        {
            var accumulator = new JArray();
            if (source == null) return accumulator;

            foreach (var node in source)
            {
                ProcessNode(node, accumulator);
            }
            return accumulator;
        }

        /// <summary>
        /// Рекурсивно обрабатывает один узел и добавляет результат в накопитель.
        /// </summary>
        private static void ProcessNode(JToken node, JArray accumulator)
        {
            if (node is JObject obj)
            {
                if (obj.TryGetValue("dummy", out var dummyObj) && bool.TryParse(dummyObj.ToString(), out var isDummy) && isDummy)
                {
                    return;
                }
                bool handled = false;

                // choose: один случайный дочерний элемент с учетом weight
                if (obj.TryGetValue("choose", out var chooseObj) && chooseObj is JArray chooseArray)
                {
                    var picked = PickWeightedRandom(chooseArray);
                    if (picked != null)
                    {
                        ProcessNode(picked, accumulator);
                    }
                    handled = true;
                }

                // bonus: все дочерние элементы
                if (obj.TryGetValue("all", out var bonusObj) && bonusObj is JArray bonusArray)
                {
                    foreach (var child in bonusArray)
                    {
                        ProcessNode(child, accumulator);
                    }
                    handled = true;
                }

                // обычный узел — добавляем как есть
                if (!handled)
                {
                    accumulator.Add(obj);
                }
            }
            else
            {
                // не объект — добавляем как есть
                accumulator.Add(node);
            }
        }

        /// <summary>
        /// Выбирает один случайный элемент из массива с учетом поля weight.
        /// Если все веса нулевые — равномерный выбор.
        /// </summary>
        private static JToken PickWeightedRandom(JArray options)
        {
            if (options == null || options.Count == 0) return null;

            var weights = new List<int>(options.Count);
            int totalWeight = 0;
            foreach (var opt in options)
            {
                int w = 1;
                if (opt is JObject o && o.TryGetValue("weight", out var wObj) && int.TryParse(wObj.ToString(), out int parsed))
                {
                    w = Math.Max(0, parsed);
                }
                weights.Add(w);
                totalWeight += w;
            }

            if (totalWeight <= 0)
            {
                return options[UnityEngine.Random.Range(0, options.Count)];
            }

            int roll = UnityEngine.Random.Range(0, totalWeight);
            int cumulative = 0;
            for (int i = 0; i < options.Count; i++)
            {
                cumulative += weights[i];
                if (roll < cumulative)
                {
                    return options[i];
                }
            }
            return options[options.Count - 1];
        }

        /// <summary>
        /// Компактно расставляет <paramref name="count"/> точек вокруг якоря <paramref name="anchor"/>:
        /// сначала сам якорь, затем клетки квадратной спирали с минимальным зазором <paramref name="minSpacing"/>.
        /// Возвращает не больше <paramref name="count"/> валидных точек (может вернуть меньше).
        /// </summary>
        private static List<CellPosition> FindClusterSpawnPoints(
            MapGrid mapGrid, Creatures creatures, CellPosition anchor,
            int count, int minSpacing = 1, int maxSpiralRadius = 6)
        {
            var points = new List<CellPosition>();
            if (count <= 0) return points;

            if (IsClusterCellValid(mapGrid, creatures, anchor, points, minSpacing))
                points.Add(anchor);

            var candidates = new List<CellPosition>();
            for (int radius = 1; points.Count < count && radius <= maxSpiralRadius; radius++)
            {
                candidates.Clear();
                for (int dx = -radius; dx <= radius; dx++)
                    for (int dy = -radius; dy <= radius; dy++)
                    {
                        // только периметр квадрата данного радиуса
                        if (Mathf.Max(Math.Abs(dx), Math.Abs(dy)) != radius) continue;
                        candidates.Add(new CellPosition(anchor.X + dx, anchor.Y + dy));
                    }

                    // перемешиваем периметр, чтобы группа не была предсказуемо «квадратной»
                    for (int i = candidates.Count - 1; i > 0; i--)
                    {
                        int j = UnityEngine.Random.Range(0, i + 1);
                        (candidates[i], candidates[j]) = (candidates[j], candidates[i]);
                    }

                    foreach (var pos in candidates)
                    {
                        if (points.Count >= count) break;
                        if (IsClusterCellValid(mapGrid, creatures, pos, points, minSpacing))
                            points.Add(pos);
                    }
            }
            return points;
        }

        /// <summary>
        /// Валидность клетки для кластера: достижимый пол, без двери/объекта/существа,
        /// и с соблюдением зазора <paramref name="minSpacing"/> от уже выбранных точек.
        /// </summary>
        private static bool IsClusterCellValid(
            MapGrid mapGrid, Creatures creatures, CellPosition pos,
            List<CellPosition> chosen, int minSpacing)
        {
            if (pos.X < 1 || pos.X >= mapGrid.MaxWidth ||
                pos.Y < 1 || pos.Y >= mapGrid.MaxHeight)
                return false;

            var cell = mapGrid.GetCell(pos.X, pos.Y);
            if (!cell.ReachableCellFlag || !cell.IsFloor ||
                cell.IsDoor || cell.IsObjBlockPass ||
                creatures.GetCreature(pos.X, pos.Y) != null)
                return false;

            foreach (var p in chosen)
                if (CellPosition.Distance(p, pos) < minSpacing)
                    return false;

            return true;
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
                        Plugin.connector?.SendResponse($"⚠ Ошибка отложенного действия: {ex.Message}");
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
                        UI.Staff.NotificationPanel.AddNotification($"Ой!");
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
                        UI.Staff.NotificationPanel.AddNotification($"Очки здоровья восстановлены");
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
                            UI.Staff.NotificationPanel.AddNotification($"У оперативника нет ран для исцеления");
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
                        UI.Staff.NotificationPanel.AddNotification($"Исцеление случайной раны");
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
                        UI.Staff.NotificationPanel.AddNotification($"Исцеление всех ран активного оперативника");
                    }, "deferred_mission_");
                }
                else if (eventId == "food")
                {
                    log.Msg($"Восстановление калорий активного оперативника (в бою)");
                    statusManager.EnqueueDeferredAction((IModContext context) => {
                        var creatures = context.State.Get<Creatures>();
                        Player player = creatures.Player;
                        player.CreatureData.Starvation.Restore(player.CreatureData.Starvation.MaxLevel);
                        UI.Staff.NotificationPanel.AddNotification($"Восстановление калорий активного оперативника");
                    }, "deferred_mission_");
                }
                else if (eventId == "spawn_items")
                {
                    if (!jsonData.TryGetValue("items", out var itemsObj) || itemsObj == null || itemsObj is JArray == false)
                    {
                        return $"Missing or invalid 'items' array in event JSON. '{jsonString}'";
                    }

                    JArray itemsArray = (JArray)itemsObj;

                    itemsArray = RandomizeArray(itemsArray);

                    foreach (var itemData in itemsArray)
                    {
                        if (itemData is JObject itemObject)
                        {
                            if (!itemObject.TryGetValue("id", out var idObj) || idObj == null)
                            {
                                Warn($"Skipping item in 'items' array due to missing 'id'.");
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
                                    Warn($"Invalid count for item '{itemId}', defaulting to 1.");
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
                                    Warn($"Не удалось создать предмет '{currentItemId}'.");
                                    return;
                                }
                                if (currentCount > item.MaxStack) currentCount = item.MaxStack;
                                item.StackCount = (short)currentCount;

                                if (!TryInvokeStatic(typeof(ItemOnFloorSystem), "SpawnItem",
                                        new object[] { itemsOnFloor, mapGrid, item, playerPos }, out _))
                                {
                                    Warn($"Не удалось вызвать ItemOnFloorSystem.SpawnItem (несовместимая сигнатура версии игры).");
                                    return;
                                }
                            }, "deferred_mission_");
                        }
                        else
                        {
                            Warn($"Item in 'items' array is not a valid object.");
                        }
                    }
                    message = "";
                }
                else if (eventId == "add_cargo")
                {
                    if (!jsonData.TryGetValue("items", out var itemsObj) || itemsObj == null || itemsObj is JArray == false)
                    {
                        return $"Missing or invalid 'items' array in event JSON. '{jsonString}'";
                    }

                    JArray itemsArray = (JArray)itemsObj;

                    itemsArray = RandomizeArray(itemsArray);

                    foreach (var itemData in itemsArray)
                    {
                        if (itemData is JObject itemObject)
                        {
                            if (!itemObject.TryGetValue("id", out var idObj) || idObj == null)
                            {
                                Warn($"Skipping item in 'items' array due to missing 'id'.");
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
                                    Warn($"Invalid count for item '{itemId}', defaulting to 1.");
                                    count = 1;
                                }
                            }

                            log.Msg($"Спавн предметов (в трюм) {itemId} x {count}");

                            string currentItemId = itemId;
                            int currentCount = count;

                            statusManager.EnqueueDeferredAction((IModContext context) => {
                                BasePickupItem item = SingletonMonoBehaviour<ItemFactory>.Instance.CreateForInventory(currentItemId);
                                if (item == null)
                                {
                                    Warn($"Не удалось создать предмет '{currentItemId}'.");
                                    return;
                                }
                                if (currentCount > item.MaxStack){
                                    Warn($"Количество предметов '{currentItemId}' в событии {currentCount} превышает размер стопки {item.MaxStack}.");
                                    currentCount = item.MaxStack;
                                }
                                item.StackCount = (short)currentCount;

                                var spaceTime = context.State.Get<SpaceTime>();
                                var magnumCargo = context.State.Get<MagnumCargo>();

                                if (spaceTime != null && magnumCargo != null && magnumCargo.ShipCargo != null && magnumCargo.ShipCargo.Count > 0)
                                {
                                    MagnumCargoSystem.AddCargo(magnumCargo, spaceTime, item, magnumCargo.ShipCargo[0]);

                                    string itemName = Localization.Get("item." + currentItemId + ".name");
                                    UI.Staff.NotificationPanel.AddNotification($"Груз принят: {itemName} x{currentCount}");
                                }
                                else
                                {
                                    Warn($"SpaceTime, MagnumCargo or ShipCargo is null/empty. Не удалось добавить '{currentItemId}' в трюм.");
                                }
                            }, "deferred_space_");
                        }
                        else
                        {
                            Warn($"Item in 'items' array is not a valid object.");
                        }
                    }
                    message = "";
                }
                else if (eventId == "spawn_enemies")
                {
                    log.Msg($"Спавн дополнительного противника (в бою)");

                    int minRadius = 5;
                    int maxRadius = 0;
                    if (jsonData.TryGetValue("min_radius", out var minRObj) && minRObj != null &&
                        int.TryParse(minRObj.ToString(), out var parsedMin))
                        minRadius = Math.Max(0, parsedMin);
                    if (jsonData.TryGetValue("max_radius", out var maxRObj) && maxRObj != null &&
                        int.TryParse(maxRObj.ToString(), out var parsedMax))
                        maxRadius = Math.Max(0, parsedMax);

                    List<(string mobClassId, int count)> specificUnits = null;
                    if (jsonData.TryGetValue("units", out var unitsObj) && unitsObj is JArray unitsArray)
                    {
                        unitsArray = RandomizeArray(unitsArray);

                        specificUnits = new List<(string, int)>();
                        foreach (var unitData in unitsArray)
                        {
                            if (unitData is JObject unitObject)
                            {
                                if (!unitObject.TryGetValue("id", out var idObj) || idObj == null)
                                {
                                    Warn($"Skipping unit in 'units' array due to missing 'id'.");
                                    continue;
                                }
                                string mobClassId = idObj.ToString();

                                int count = 1;
                                if (unitObject.TryGetValue("count", out var countObj) && countObj != null)
                                {
                                    if (int.TryParse(countObj.ToString(), out int parsedCount))
                                    {
                                        count = Math.Max(1, parsedCount);
                                    }
                                    else
                                    {
                                        Warn($"Invalid count for unit '{mobClassId}', defaulting to 1.");
                                    }
                                }

                                specificUnits.Add((mobClassId, count));
                            }
                        }
                        if (specificUnits.Count == 0) specificUnits = null;
                    }

                    statusManager.EnqueueDeferredAction((IModContext context) => {
                        var state = context.State;
                        var creatures = state.Get<Creatures>();
                        var mapGrid = state.Get<MapGrid>();
                        var mercenaries = state.Get<Mercenaries>();
                        var perkFactory = state.Get<PerkFactory>();
                        var difficulty = state.Get<Difficulty>();
                        var raidMetadata = state.Get<RaidMetadata>();
                        var turnController = state.Get<TurnController>();
                        var statistics = state.Get<Statistics>();
                        //var debugData = state.Get<DungeonGeneratedDebugData>();
                        var factions = state.Get<Factions>();
                        var missions = state.Get<Missions>();
                        var locationMetadata = state.Get<LocationMetadata>();

                        if (locationMetadata.Plan == null)
                        {
                            Warn($"locationMetadata.Plan is null skip units spawn");
                            return;
                        }

                        var mission = missions.Get(raidMetadata);
                        var faction = factions.Get(mission.VictimFactionId);
                        int techLevel = Mathf.Max(mission.MinTechLevel, faction.CurrentTechLevel);
                        string factionId = faction.Id;
                        CellPosition playerPos = creatures.Player.CreatureData.Position;

                        // Определяем список mobClassId для спавна
                        List<(string mobClassId, int count, bool isLeader)> spawnList = new List<(string, int, bool)>();

                        if (specificUnits != null)
                        {
                            // Конкретный спавн
                            foreach (var (mobClassId, count) in specificUnits)
                            {
                                for (int i = 0; i < count; i++)
                                {
                                    spawnList.Add((mobClassId, 1, false));
                                }
                            }
                        }
                        else
                        {
                            // Случайный спавн через дроп-таблицы текущей локации
                            var monstersTableIds = locationMetadata.Plan.MonstersTableIds;
                            float points = locationMetadata.Plan.MonstersPointsLimit / 2f;

                            var units = UnitGenerationSystem.GenerateUnitsByPoints(
                                statistics, difficulty, monstersTableIds, factionId,
                                points, techLevel,
                                new UnitGenerationConditions { IgnoreImmobile = true }
                            );

                            foreach (var unit in units)
                            {
                                unit.GroupIndex = raidMetadata.FreeGroupIndex++;
                                foreach (var member in unit)
                                {
                                    spawnList.Add((member.MobClassId, 1, member.IsLeader));
                                }
                            }
                        }

                        if (spawnList.Count == 0)
                        {
                            Warn("Не удалось сгенерировать противников для спавна.");
                            return;
                        }

                        // Спавним каждого
                        int groupIndex = raidMetadata.FreeGroupIndex++;
                        var anchor = SpawnSystem.FindValidSpawnPoint(
                            mapGrid, creatures, playerPos, minRadius, 1000, maxRadius);
                        if (anchor.Equals(CellPosition.Zero))
                        {
                            Warn("Не удалось найти валидную точку-якорь для группы противников.");
                            return;
                        }
                        var clusterPoints = FindClusterSpawnPoints(
                            mapGrid, creatures, anchor, spawnList.Count, minSpacing: 1, maxSpiralRadius: 6);

                        int spawnedCount = 0;
                        for (int idx = 0; idx < spawnList.Count; idx++)
                        {
                            var (mobClassId, _, isLeader) = spawnList[idx];

                            CellPosition spawnPos = idx < clusterPoints.Count
                                ? clusterPoints[idx]
                                : SpawnSystem.FindValidSpawnPoint(
                                    mapGrid, creatures, anchor, 0, 200, 8);

                            if (spawnPos.Equals(CellPosition.Zero))
                            {
                                Warn($"Не удалось найти точку спавна для '{mobClassId}'.");
                                continue;
                            }

                            var monster = CreatureSystem.SpawnMonsterFromMobClass(
                                mercenaries, perkFactory, difficulty,
                                creatures, raidMetadata, turnController,
                                mobClassId, spawnPos,
                                groupIndex: groupIndex,
                                spawnEquipment: true,
                                isLeader: isLeader,
                                techLevelLimit: techLevel,
                                factionId: factionId
                            );

                            if (monster != null)
                            {
                                spawnedCount++;
                                FixMonsterLocalizationId(monster.CreatureData);
                                log.Msg($"Спавнен: '{mobClassId}' на ({spawnPos.X}, {spawnPos.Y})");
                            }
                            else
                            {
                                Warn($"Не удалось создать юнит '{mobClassId}'.");
                            }
                        }
                        if (spawnedCount > 0)
                        {
                            int dist = Mathf.RoundToInt(playerPos.Distance(anchor));
                            string compass = DirectionToCompassRu(playerPos.CalcDirection(anchor));
                            string notifyText = spawnedCount == 1
                                ? $"Подкрепление противника: враг к {compass}, ~{dist} кл."
                                : $"Подкрепление противника: новые враги x{spawnedCount}! К {compass}, ~{dist} кл.";
                            UI.Staff.NotificationPanel.AddNotification(notifyText);
                            Plugin.connector?.SendResponse("⚠ " + notifyText);
                        }
                    }, "deferred_mission_");
                    message = "";
                }
                else
                {
                    Plugin.Logger.Warning($"Unknown event received: {eventId}");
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
