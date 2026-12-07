using System;
using System.Reflection;

namespace PlanetMiner
{
    /// <summary>
    /// Bookkeeping for starfi5h's SampleAndHoldSim (soft dependency, found by reflection, no reference).
    ///
    /// With that mod a remote factory runs only on its "working" ticks ((index + gameTick) % N == 0, N = UpdatePeriod);
    /// the local factory runs every tick when FocusLocalFactory is on. On the N - 1 idle ticks after a working tick the
    /// mod (a) adds the station storage change of the working tick again, but only the change made OUTSIDE its transport
    /// window (task 1700 FactoryLabResearch .. the barrier after 1800), and (b) does not clear the factory's production
    /// registers, so every amount registered on a working tick is counted N times. Gas giants are the exception to (b).
    ///
    /// The miner runs as a postfix of FactorySystem.GameTickLabResearchMode, i.e. inside task 1700, inside that window.
    /// So nothing the miner does to a station (ore / water / oil into the slots, fuel taken out) is replayed, and
    /// station.energy and the veins are never replayed at all. The miner therefore has to:
    ///  - catch up the mining passes that fell on idle ticks itself (<see cref="DuePasses"/>), each pass mining, paying
    ///    energy, burning fuel and depleting veins exactly as a vanilla pass does;
    ///  - register only 1/N of what it mines in the production statistics, because the mod counts it N times
    ///    (<see cref="ScaleStat"/>, remainder carried per factory and item, never lost).
    /// Without the mod none of this runs and the miner behaves exactly as before.
    ///
    /// Planet Freeze (based on SampleAndHoldSim; assembly and namespace PlanetFreeze, https://github.com/luojiesi/PlanetFreeze)
    /// adds FreezeManager.StatDivisor(int):
    /// when present it decides the divisor (N Normal, 1 every-tick and frozen factories), Planet Freeze calls
    /// <see cref="MinerPatch.MineFrozenFactory"/> for frozen factories (they never run the postfix) and takes what was mined
    /// with <see cref="MinerPatch.TakeMined"/> (left out of its measured statistics).
    /// </summary>
    internal static class SampleAndHoldCompat
    {
        /// <summary>Most passes made up in one call (protects against gaps such as a load or a long pause).</summary>
        public const int MaxCatchUpPasses = 64;

        private static volatile bool _resolved;
        private static bool _available;
        private static Func<int> _getUpdatePeriod;
        private static Func<int> _getFocusFactoryIndex;
        private static Func<int, int> _getStatDivisor;

        /// <summary>Whether the loaded mod is Planet Freeze (it then decides the statistics divisor).</summary>
        public static bool HasFreeze
        {
            get
            {
                EnsureResolved();
                return _getStatDivisor != null;
            }
        }
        private static readonly object _initLock = new object();

        /// <summary>Whether SampleAndHoldSim is loaded (resolved once, on the first mining call).</summary>
        public static bool Available
        {
            get
            {
                EnsureResolved();
                return _available;
            }
        }

        /// <summary>SampleAndHoldSim's UpdatePeriod N (1 = every factory every tick).</summary>
        public static int UpdatePeriod
        {
            get
            {
                int n = _getUpdatePeriod();
                return n < 1 ? 1 : n;
            }
        }

        /// <summary>
        /// How many times SampleAndHoldSim counts an amount this factory registers in the current tick: 1 for a factory
        /// that runs every tick (N = 1, or the focused local factory) and for gas giants, N for the others.
        /// </summary>
        public static int StatRepeat(PlanetFactory factory, PlanetData planet)
        {
            // Planet Freeze answers this itself (0 = frozen factory: register nothing).
            if (_getStatDivisor != null)
            {
                int d = _getStatDivisor(factory.index);
                if (d < 0)
                {
                    return 1;
                }

                // gas giants: registers cleared on idle ticks (as below), whatever Planet Freeze could read from GameMain
                return d > 1 && planet != null && planet.type == EPlanetType.Gas ? 1 : d;
            }

            int n = UpdatePeriod;
            if (n <= 1)
            {
                return 1;
            }

            if (factory.index == _getFocusFactoryIndex())
            {
                return 1;
            }

            // ManagerLogic.PrepareTick clears the registers of idle gas giants every tick.
            if (planet != null && planet.type == EPlanetType.Gas)
            {
                return 1;
            }

            return n;
        }

        /// <summary>
        /// Mining passes due at <paramref name="tick"/>. Pass p falls on the tick where tick + factoryIndex = p * interval,
        /// the same ticks vanilla PlanetMiner mines on. Every pass that has fallen since the last call is due now, so a
        /// factory called every tick gets exactly the vanilla passes and one called every N-th tick gets them all, late.
        /// First call, an interval change (mining speed research) or time running backwards (load) re-arm the counter
        /// and give what vanilla gives on this tick (1 if the tick is a pass tick, else 0).
        /// </summary>
        public static int DuePasses(ref long lastPass, ref int lastInterval, long tick, int factoryIndex, int interval, out long firstPass)
        {
            long key = tick + factoryIndex;
            long pass = FloorDiv(key, interval);
            long due;
            if (lastInterval != interval || lastPass == long.MinValue || pass < lastPass)
            {
                due = key - pass * interval == 0 ? 1 : 0;
            }
            else
            {
                due = pass - lastPass;
                if (due > MaxCatchUpPasses)
                {
                    due = MaxCatchUpPasses;
                }
            }

            lastPass = pass;
            lastInterval = interval;
            firstPass = pass - due + 1;
            return (int)due;
        }

        /// <summary>Tick that pass <paramref name="pass"/> belongs to (tick + factoryIndex = pass * interval).</summary>
        public static long PassTick(long pass, int interval, int factoryIndex)
        {
            return pass * interval - factoryIndex;
        }

        /// <summary>
        /// Amount to register for <paramref name="amount"/> newly mined items when the register is counted
        /// <paramref name="repeat"/> times. The part that does not divide evenly stays in <paramref name="carry"/> (in
        /// items) and is registered with the next amount, so registered * repeat over time equals what was mined.
        /// </summary>
        public static int ScaleStat(ref int carry, int amount, int repeat)
        {
            if (repeat <= 1)
            {
                int all = carry + amount;
                carry = 0;
                return all;
            }

            int total = carry + amount;
            int registered = total / repeat;
            carry = total - registered * repeat;
            return registered;
        }

        private static long FloorDiv(long a, long b)
        {
            long q = a / b;
            if ((a % b != 0) && ((a < 0) != (b < 0)))
            {
                q--;
            }

            return q;
        }

        private static void EnsureResolved()
        {
            if (_resolved)
            {
                return;
            }

            lock (_initLock)
            {
                if (_resolved)
                {
                    return;
                }

                try
                {
                    // starfi5h's SampleAndHoldSim (assembly and namespace "SampleAndHoldSim") or Planet Freeze, which is
                    // based on it (assembly and namespace "PlanetFreeze", https://github.com/luojiesi/PlanetFreeze); both
                    // have MainManager.UpdatePeriod / FocusFactoryIndex, Planet Freeze also FreezeManager.StatDivisor.
                    Type mainManager = null;
                    string ns = null;
                    foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        string name = assembly.GetName().Name;
                        if (name == "SampleAndHoldSim" || name == "PlanetFreeze")
                        {
                            mainManager = assembly.GetType(name + ".MainManager", false);
                            if (mainManager != null)
                            {
                                ns = name;
                                break;
                            }
                        }
                    }

                    if (mainManager != null)
                    {
                        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                        MethodInfo period = mainManager.GetProperty("UpdatePeriod", flags)?.GetGetMethod(true);
                        MethodInfo focus = mainManager.GetProperty("FocusFactoryIndex", flags)?.GetGetMethod(true);
                        if (period != null && focus != null && period.ReturnType == typeof(int) && focus.ReturnType == typeof(int))
                        {
                            _getUpdatePeriod = (Func<int>)Delegate.CreateDelegate(typeof(Func<int>), period);
                            _getFocusFactoryIndex = (Func<int>)Delegate.CreateDelegate(typeof(Func<int>), focus);
                            _available = true;

                            // Planet Freeze: FreezeManager.StatDivisor(int factoryIndex)
                            MethodInfo divisor = mainManager.Assembly.GetType(ns + ".FreezeManager", false)?
                                .GetMethod("StatDivisor", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int) }, null);
                            if (divisor != null && divisor.ReturnType == typeof(int))
                            {
                                _getStatDivisor = (Func<int, int>)Delegate.CreateDelegate(typeof(Func<int, int>), divisor);
                            }
                        }
                    }
                }
                catch
                {
                    _available = false;
                }
                finally
                {
                    _resolved = true;
                }
            }
        }
    }
}
