using System.Collections.Generic;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace Combat.Integration.Core
{
    // Two points of Unity's frame for the battle workers (LocalBattleSource). Join at the start of EarlyUpdate, before
    // any script of the frame reads the battle. Post at the start of PostLateUpdate, after the last LateUpdate, so the
    // worker steps while Unity renders. The systems are installed once, before the first scene, so a battle that
    // starts in the middle of a frame does not change the player loop; without workers they do nothing.
    internal static class BattleWorkerLoop
    {
        public static void Add(LocalBattleSource source) => Sources.Add(source);

        public static void Remove(LocalBattleSource source) => Sources.Remove(source);

        // A play session starts without workers. Without a domain reload the list and the systems of the last one can
        // remain; with one, the systems can remain with the old delegates. So the old systems go first.
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            Sources.Clear();
            Install(LocalBattleSource.WorkerSupported);
        }

        private static void Join()
        {
            for (var i = 0; i < Sources.Count; ++i)
                Sources[i].Join();
        }

        private static void Post()
        {
            for (var i = 0; i < Sources.Count; ++i)
                Sources[i].Post();
        }

        private static void Install(bool add)
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            var systems = loop.subSystemList;
            for (var i = 0; i < systems.Length; ++i)
            {
                var list = new List<PlayerLoopSystem>(systems[i].subSystemList ?? new PlayerLoopSystem[0]);
                list.RemoveAll(item => item.type == typeof(JoinStep) || item.type == typeof(PostStep));
                if (add && systems[i].type == typeof(EarlyUpdate))
                    list.Insert(0, new PlayerLoopSystem { type = typeof(JoinStep), updateDelegate = Join });
                if (add && systems[i].type == typeof(PostLateUpdate))
                    list.Insert(0, new PlayerLoopSystem { type = typeof(PostStep), updateDelegate = Post });
                systems[i].subSystemList = list.ToArray();
            }

            loop.subSystemList = systems;
            PlayerLoop.SetPlayerLoop(loop);
        }

        private struct JoinStep { }
        private struct PostStep { }

        private static readonly List<LocalBattleSource> Sources = new List<LocalBattleSource>();
    }
}
