using System;
using System.Collections.Generic;
using System.Text;
using LockstepKit.Core.Snapshot;
using LockstepKit.Simulation.Deterministic;

namespace LockstepKit.Simulation
{
    /// <summary>
    /// 등록된 <see cref="ISimSystem"/>들과 결정론적 난수(<see cref="DeterministicRandom"/>)를 통합 관리하는 시뮬레이션 월드 컨테이너.
    /// 게임별 매니저를 직접 참조하는 대신 등록식으로 틱·해시·스냅샷·Desync 리포트를 일괄 처리합니다.
    /// </summary>
    public sealed class SimulationWorld
    {
        private readonly List<ISimSystem> _systems = new List<ISimSystem>(16);
        private bool _sorted = true;

        public DeterministicRandom Random { get; } = new DeterministicRandom(1);

        public IReadOnlyList<ISimSystem> Systems => _systems;

        public void RegisterSystem(ISimSystem system)
        {
            if (system == null) throw new ArgumentNullException(nameof(system));
            if (_systems.Contains(system)) return;
            _systems.Add(system);
            _sorted = false;
        }

        public void UnregisterSystem(ISimSystem system)
        {
            _systems.Remove(system);
        }

        public void ClearSystems()
        {
            _systems.Clear();
            _sorted = true;
        }

        private void EnsureSorted()
        {
            if (_sorted) return;
            _systems.Sort((a, b) =>
            {
                int c = a.Order.CompareTo(b.Order);
                return c != 0 ? c : string.CompareOrdinal(a.Name, b.Name);
            });
            _sorted = true;
        }

        public void Reset(uint seed)
        {
            EnsureSorted();
            Random.Reset(seed);
            for (int i = 0; i < _systems.Count; i++)
                _systems[i].ResetForSimulation();
        }

        public void UpdateTick(int tick)
        {
            EnsureSorted();
            for (int i = 0; i < _systems.Count; i++)
                _systems[i].UpdateTick(tick);
        }

        /// <summary>결정론적 전체 상태 해시 (난수 + 등록 시스템 순서대로 결합).</summary>
        public uint ComputeStateHash()
        {
            EnsureSorted();
            uint hash = Random.State;
            for (int i = 0; i < _systems.Count; i++)
            {
                uint sub = _systems[i].ComputeStateHash();
                hash = unchecked((hash * SimulationConst.HashPrime1) ^ (sub + SimulationConst.HashPrime2 * (uint)(i + 1)));
            }
            return hash;
        }

        public void WriteSnapshot(SnapshotWriter w)
        {
            EnsureSorted();
            if (w.Segmenting) w.Segment("World.Random");
            Random.WriteSnapshot(w);

            w.Int("SystemCount", _systems.Count);
            for (int i = 0; i < _systems.Count; i++)
            {
                var sys = _systems[i];
                if (w.Segmenting) w.Segment("Sys." + sys.Name);
                w.Str("SysName", sys.Name);
                int lenPos = w.ReserveInt("SysLen");
                int start = w.Length;
                sys.WriteSnapshot(w);
                w.PatchInt(lenPos, w.Length - start);
            }
        }

        public void ReadSnapshot(SnapshotReader r)
        {
            EnsureSorted();
            Random.ReadSnapshot(r);

            int count = r.Int();
            for (int i = 0; i < count; i++)
            {
                string name = r.Str();
                int len = r.Int();
                ISimSystem target = null;
                for (int k = 0; k < _systems.Count; k++)
                {
                    if (string.Equals(_systems[k].Name, name, StringComparison.Ordinal))
                    {
                        target = _systems[k];
                        break;
                    }
                }
                if (target != null)
                {
                    int before = r.Position;
                    target.ReadSnapshot(r);
                    int consumed = r.Position - before;
                    if (consumed != len)
                        throw new InvalidOperationException($"스냅샷 길이 불일치: {name} (예상 {len}, 실제 {consumed})");
                }
                else
                {
                    r.Skip(len);
                }
            }
        }

        public string BuildDesyncReport(int tick)
        {
            EnsureSorted();
            var sb = new StringBuilder(512);
            sb.AppendLine($"[Tick {tick}] FinalHash=0x{ComputeStateHash():X8} RngHash=0x{Random.State:X8}");
            for (int i = 0; i < _systems.Count; i++)
            {
                var sys = _systems[i];
                sb.Append("  [").Append(sys.Name).Append("] hash=0x").Append(sys.ComputeStateHash().ToString("X8"))
                  .Append(" | ").AppendLine(sys.DescribeState() ?? "");
            }
            return sb.ToString();
        }
    }
}
