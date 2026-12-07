using System.Collections.Generic;
using HarmonyLib;

namespace PlanetMiner
{
    /// <summary>
    /// The mining pass itself: for every station slot that supplies a mined item, take what the
    /// station can pay for out of the planet's veins.
    /// </summary>
    public static class MinerPatch
    {
        /// <summary>
        /// Entry for Planet Freeze (based on SampleAndHoldSim), which calls it (by reflection) every tick for each frozen
        /// factory: such a factory never runs GameTickLabResearchMode, so the postfix below never fires for it. Same work as
        /// the postfix (due passes counted by gameTick, veins, energy, fuel). What it mines is registered in the production
        /// statistics as it happens (Planet Freeze's StatDivisor is 1 for a frozen factory, and it leaves mining out of the
        /// measured average: see <see cref="TakeMined"/>).
        /// </summary>
        public static void MineFrozenFactory(FactorySystem factorySystem)
        {
            Miner(factorySystem);
        }

        /// <summary>
        /// Entry for Planet Freeze: adds to <paramref name="into"/> what this mod mined in factory
        /// <paramref name="factoryIndex"/> since the last call (item id -> items, as mined, before any statistics divisor)
        /// and forgets it. Planet Freeze subtracts it from a measured factory's statistics, so the frozen average does not keep
        /// reporting mining that stops when the slots are full. Returns whether anything was added.
        /// </summary>
        public static bool TakeMined(int factoryIndex, Dictionary<int, long> into)
        {
            FactoryState state = FactoryStates.Get(factoryIndex);
            lock (state.SyncRoot)
            {
                if (state.MinedLog.Count == 0)
                {
                    return false;
                }

                if (into != null)
                {
                    foreach (KeyValuePair<int, long> kv in state.MinedLog)
                    {
                        into.TryGetValue(kv.Key, out long v);
                        into[kv.Key] = v + kv.Value;
                    }
                }

                state.MinedLog.Clear();
                return true;
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(FactorySystem), "GameTickLabResearchMode")]
        private static void Miner(FactorySystem __instance)
        {
            if (__instance == null || __instance.planet == null)
            {
                return;
            }

            GameHistoryData history = GameMain.history;
            if (history == null)
            {
                return;
            }

            float miningSpeedScale = history.miningSpeedScale;
            if (miningSpeedScale <= 0f)
            {
                return;
            }

            PlanetFactory factory = __instance.factory;
            if (factory == null)
            {
                return;
            }

            PlanetData planet = __instance.planet;
            if (planet == null)
            {
                return;
            }

            if (PlanetMiner.PlanetRadiusLimitEnabled && planet.radius >= PlanetMiner.MaxPlanetRadius)
            {
                return;
            }

            int interval = (int)(120f / miningSpeedScale);
            if (interval <= 0)
            {
                interval = 1;
            }

            int factoryIndex = factory.index;
            long tick = GameMain.gameTick;

            // With SampleAndHoldSim a remote factory is called only every N-th tick: the passes are counted instead of
            // tested on this tick alone (see SampleAndHoldCompat). Without it: the vanilla test, unchanged.
            bool sampleAndHold = SampleAndHoldCompat.Available;
            if (!sampleAndHold && (tick + factoryIndex) % interval != 0)
            {
                return;
            }

            if (MiningCompat.IsOptimizedByWeaver(__instance))
            {
                return;
            }

            PlanetTransport transport = factory.transport;
            if (transport == null || transport.stationPool == null)
            {
                return;
            }

            FactoryState state = FactoryStates.Get(factoryIndex);
            lock (state.SyncRoot)
            {
                FactoryStates.Prepare(state, factory, __instance.planet.id);

                int[] productRegister = null;
                if (GameMain.statistics != null && GameMain.statistics.production != null)
                {
                    FactoryProductionStat[] factoryStatPool = GameMain.statistics.production.factoryStatPool;
                    if (factoryStatPool != null && (uint)factoryIndex < (uint)factoryStatPool.Length)
                    {
                        FactoryProductionStat stat = factoryStatPool[factoryIndex];
                        productRegister = stat?.productRegister;
                    }
                }

                if (!sampleAndHold)
                {
                    MinePass(__instance, history, factory, transport, state, productRegister, tick, interval, 1, true);
                    return;
                }

                int due = SampleAndHoldCompat.DuePasses(ref state.LastPass, ref state.LastInterval, tick, factoryIndex, interval, out long firstPass);
                if (due <= 0)
                {
                    return;
                }

                int statRepeat = SampleAndHoldCompat.StatRepeat(factory, planet);
                for (int p = 0; p < due; p++)
                {
                    long passTick = SampleAndHoldCompat.PassTick(firstPass + p, interval, factoryIndex);
                    // Negative counts are SampleAndHoldSim's own replay debt (it allows down to -64 N): leave them.
                    MinePass(__instance, history, factory, transport, state, productRegister, passTick, interval, statRepeat, false);
                }
            }
        }

        /// <summary>
        /// One mining pass over every station of the factory, as of <paramref name="tick"/> (a tick where
        /// tick + factory index is a multiple of <paramref name="interval"/>). <paramref name="statRepeat"/> is how many
        /// times the production statistics will count what is registered now (1 without SampleAndHoldSim).
        /// </summary>
        private static void MinePass(FactorySystem __instance, GameHistoryData history, PlanetFactory factory, PlanetTransport transport,
            FactoryState state, int[] productRegister, long tick, int interval, int statRepeat, bool clampNegative)
        {
            {
                float miningSpeedScale = history.miningSpeedScale;
                VeinData[] veinPool = state.VeinPool;
                int waterItemId = __instance.planet.waterItemId;
                float miningCostRate = history.miningCostRate;
                long energyPerItem = PlanetMiner.EnergyPerItemEnabled
                    ? EnergyCost.GetEnergyPerItem(PlanetMiner.EnergyCostMultiplier, miningSpeedScale)
                    : 0L;
                StationComponent[] stationPool = transport.stationPool;
                double costFrac = state.CostFrac;

                for (int s = 0; s < stationPool.Length; s++)
                {
                    StationComponent station = stationPool[s];
                    if (station?.storage == null)
                    {
                        continue;
                    }

                    StationStore[] storage = station.storage;
                    bool generatedEnergy = false;

                    // Burn fuel whenever the charge is below half, not only when a slot mines this pass: a station
                    // whose mining slots are all full would otherwise never charge, and its drones and vessels stall.
                    if (!station.isCollector && !station.isVeinCollector
                        && station.energy < station.energyMax / 2
                        && HasMiningSlot(storage, state, waterItemId))
                    {
                        StationEnergy.Generate(station);
                        generatedEnergy = true;
                    }

                    // A station that is short of energy mines "what it can pay for", slot by slot, so the first
                    // slots swallow a small trickle (a weak grid, a few solar panels) and the fuel slot behind them
                    // never gets its first item: the station cannot start. With MineFuelSlotFirst the fuel slot
                    // takes its turn first.
                    int fuelIndex = storage.Length - 2;
                    bool fuelFirst = PlanetMiner.MineFuelSlotFirst
                        && fuelIndex > 0
                        && !station.isCollector && !station.isVeinCollector;

                    for (int n = 0; n < storage.Length; n++)
                    {
                        int k = fuelFirst ? SlotInFuelFirstOrder(n, fuelIndex) : n;
                        StationStore slot = storage[k];
                        if (clampNegative && slot.count < 0)
                        {
                            slot.count = 0;
                            storage[k].count = 0;
                        }

                        int itemId = slot.itemId;
                        if ((int)slot.localLogic != 2)
                        {
                            VeinMining.ClearOilFraction(state, s, k);
                            continue;
                        }

                        if (itemId <= 0)
                        {
                            VeinMining.ClearOilFraction(state, s, k);
                            continue;
                        }

                        bool hasVeins = state.VeinsByItem.TryGetValue(itemId, out List<int> indices);
                        bool isOil = hasVeins && MiningCompat.IsOilItem(itemId);
                        if (!isOil)
                        {
                            VeinMining.ClearOilFraction(state, s, k);
                        }

                        if (slot.max <= slot.count)
                        {
                            continue;
                        }

                        if (hasVeins)
                        {
                            // Ore veins in MiningMachine mode pay per mined item; everything else pays the fixed cost.
                            bool payPerItem = energyPerItem > 0L && !isOil;
                            long energyWanted = payPerItem ? indices.Count * energyPerItem : PlanetMiner.uesEnergy;
                            long energyNeeded = payPerItem ? energyPerItem : PlanetMiner.uesEnergy;

                            if (station.energy < energyWanted && !generatedEnergy)
                            {
                                StationEnergy.Generate(station);
                                generatedEnergy = true;
                            }

                            if (station.energy < energyNeeded)
                            {
                                continue;
                            }

                            int addInt = 0;
                            if (isOil)
                            {
                                double produced = VeinMining.SumOilOutput(indices, veinPool, itemId, out bool cacheStale);
                                if (cacheStale)
                                {
                                    FactoryStates.RebuildVeinCache(state, veinPool);
                                    if (!state.VeinsByItem.TryGetValue(itemId, out indices))
                                    {
                                        VeinMining.ClearOilFraction(state, s, k);
                                        continue;
                                    }

                                    produced = VeinMining.SumOilOutput(indices, veinPool, itemId, out cacheStale);
                                    if (cacheStale)
                                    {
                                        state.RebuildRequested = true;
                                        continue;
                                    }
                                }

                                addInt = VeinMining.AccumulateOilOutput(state, s, k, itemId, produced);
                            }
                            else
                            {
                                int total = indices.Count;
                                int count = total;
                                int first = 0;
                                if (payPerItem && station.energy < energyWanted)
                                {
                                    // Not enough energy for every vein: mine what the station can pay for,
                                    // starting at a different vein each pass so they deplete evenly.
                                    count = (int)(station.energy / energyPerItem);
                                    first = (int)((tick / interval) % total);
                                }

                                bool cacheStale = false;
                                for (int i = 0; i < count; i++)
                                {
                                    if (VeinMining.TryMine(veinPool, indices[(first + i) % total], itemId, miningCostRate, factory, ref costFrac, out bool changedCache))
                                    {
                                        addInt++;
                                    }

                                    if (changedCache)
                                    {
                                        cacheStale = true;
                                        break;
                                    }
                                }

                                if (cacheStale)
                                {
                                    FactoryStates.RebuildVeinCache(state, veinPool);
                                }
                            }

                            if (addInt <= 0)
                            {
                                continue;
                            }

                            storage[k].count += addInt;
                            AddStat(productRegister, state, statRepeat, itemId, addInt);
                            station.energy -= payPerItem ? addInt * energyPerItem : PlanetMiner.uesEnergy;
                        }
                        else if (itemId == waterItemId)
                        {
                            if (station.energy < PlanetMiner.uesEnergy && !generatedEnergy)
                            {
                                StationEnergy.Generate(station);
                                generatedEnergy = true;
                            }

                            if (station.energy < PlanetMiner.uesEnergy)
                            {
                                continue;
                            }

                            storage[k].count += 100;
                            AddStat(productRegister, state, statRepeat, itemId, 100);
                            station.energy -= PlanetMiner.uesEnergy;
                        }
                    }
                }

                state.CostFrac = costFrac;
            }
        }

        /// <summary>
        /// Registers mined items in the production statistics. statRepeat 1 with nothing carried is the vanilla path;
        /// otherwise only 1/statRepeat is registered (SampleAndHoldSim counts it statRepeat times) and the rest carried;
        /// statRepeat 0 registers nothing (older Planet Freeze builds for a frozen factory). With Planet Freeze every
        /// mined amount is also logged for <see cref="TakeMined"/>.
        /// </summary>
        private static void AddStat(int[] productRegister, FactoryState state, int statRepeat, int itemId, int amount)
        {
            if (SampleAndHoldCompat.HasFreeze)
            {
                state.MinedLog.TryGetValue(itemId, out long logged);
                state.MinedLog[itemId] = logged + amount;
            }

            if (statRepeat == 0)
            {
                return; // PlanetFreeze: frozen factory, its registers are set from the measured average
            }

            if (statRepeat <= 1 && state.StatCarry.Count == 0)
            {
                VeinMining.AddProductStat(productRegister, itemId, amount);
                return;
            }

            state.StatCarry.TryGetValue(itemId, out int carry);
            int registered = SampleAndHoldCompat.ScaleStat(ref carry, amount, statRepeat);
            if (carry == 0)
            {
                state.StatCarry.Remove(itemId);
            }
            else
            {
                state.StatCarry[itemId] = carry;
            }

            VeinMining.AddProductStat(productRegister, itemId, registered);
        }

        /// <summary>
        /// Slot visited at step <paramref name="n"/> when the fuel slot goes first: the fuel slot, then the
        /// other slots in their usual order.
        /// </summary>
        internal static int SlotInFuelFirstOrder(int n, int fuelIndex)
        {
            if (n == 0)
            {
                return fuelIndex;
            }

            return n <= fuelIndex ? n - 1 : n;
        }

        /// <summary>
        /// Whether any slot is a mining slot: local demand on an item that this planet's veins or ocean supply.
        /// </summary>
        private static bool HasMiningSlot(StationStore[] storage, FactoryState state, int waterItemId)
        {
            for (int k = 0; k < storage.Length; k++)
            {
                int itemId = storage[k].itemId;
                if ((int)storage[k].localLogic == 2 && itemId > 0
                    && (itemId == waterItemId || state.VeinsByItem.ContainsKey(itemId)))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
