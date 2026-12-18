using System;
using System.Collections.Generic;
using System.Text;
using LockstepKit.Core;
using LockstepKit.Core.Snapshot;
using LockstepKit.Simulation;
using LockstepKit.Simulation.Commands;
using LockstepKit.Simulation.Deterministic;

namespace LockstepKit.Tests
{
    /// <summary>
    /// 키트 재활용 예시이자 헤드리스 검증용 미니 RTS 유닛 시스템 (<see cref="ISimSystem"/> 구현 예).
    /// 모든 좌표·이동·전투를 정수(mm) 기반으로 처리해 플랫폼 무관 결정론을 보장합니다.
    /// </summary>
    internal sealed class MiniUnitSystem : ISimSystem
    {
        public sealed class Unit
        {
            public int Id;
            public int OwnerPlayerId;
            public int Xmm;
            public int Zmm;
            public int TargetXmm;
            public int TargetZmm;
            public bool HasMoveTarget;
            public int Hp;
            public int AttackTargetId;
        }

        public string Name => "MiniUnitSystem";
        public int Order => 10;

        private readonly List<Unit> _units = new List<Unit>(32);
        private int _nextUnitId = 1;
        private readonly DeterministicRandom _rng;

        public IReadOnlyList<Unit> Units => _units;

        public MiniUnitSystem(DeterministicRandom rng)
        {
            _rng = rng;
        }

        public void ResetForSimulation()
        {
            _units.Clear();
            _nextUnitId = 1;
        }

        public Unit SpawnUnit(int ownerPlayerId, int xMm, int zMm, int hp = 100)
        {
            var u = new Unit
            {
                Id = _nextUnitId++,
                OwnerPlayerId = ownerPlayerId,
                Xmm = xMm,
                Zmm = zMm,
                TargetXmm = xMm,
                TargetZmm = zMm,
                HasMoveTarget = false,
                Hp = hp,
                AttackTargetId = -1
            };
            _units.Add(u);
            return u;
        }

        public Unit FindUnit(int id)
        {
            for (int i = 0; i < _units.Count; i++)
                if (_units[i].Id == id) return _units[i];
            return null;
        }

        public void IssueMove(int playerId, int[] unitIds, int targetXmm, int targetZmm)
        {
            if (unitIds == null) return;
            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerPlayerId != playerId || u.Hp <= 0) continue;
                u.TargetXmm = targetXmm;
                u.TargetZmm = targetZmm;
                u.HasMoveTarget = true;
                u.AttackTargetId = -1;
            }
        }

        public void IssueAttack(int playerId, int[] unitIds, int targetId)
        {
            if (unitIds == null) return;
            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerPlayerId != playerId || u.Hp <= 0) continue;
                u.AttackTargetId = targetId;
                u.HasMoveTarget = false;
            }
        }

        public void UpdateTick(int tick)
        {
            const int speedPerTickMm = 250; // 5 units/sec at 20Hz

            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp <= 0) continue;

                if (u.HasMoveTarget)
                {
                    int dx = u.TargetXmm - u.Xmm;
                    int dz = u.TargetZmm - u.Zmm;
                    int stepX = Math.Sign(dx) * Math.Min(Math.Abs(dx), speedPerTickMm);
                    int stepZ = Math.Sign(dz) * Math.Min(Math.Abs(dz), speedPerTickMm);
                    u.Xmm += stepX;
                    u.Zmm += stepZ;
                    if (u.Xmm == u.TargetXmm && u.Zmm == u.TargetZmm)
                        u.HasMoveTarget = false;
                }
                else if (u.AttackTargetId > 0)
                {
                    var target = FindUnit(u.AttackTargetId);
                    if (target == null || target.Hp <= 0)
                    {
                        u.AttackTargetId = -1;
                    }
                    else
                    {
                        int dmg = 5 + _rng.Range(0, 4); // 결정론적 난수 데미지
                        target.Hp = Math.Max(0, target.Hp - dmg);
                    }
                }
            }
        }

        public uint ComputeStateHash()
        {
            uint hash = (uint)_nextUnitId * SimulationConst.HashPrime1;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                hash ^= unchecked((uint)(u.Id * SimulationConst.HashPrime1));
                hash ^= unchecked((uint)(u.OwnerPlayerId * SimulationConst.HashPrime2));
                hash ^= unchecked((uint)(u.Xmm * SimulationConst.HashPrime3));
                hash ^= unchecked((uint)(u.Zmm * SimulationConst.HashPrime1));
                hash ^= unchecked((uint)(u.Hp * SimulationConst.HashPrime2));
                hash ^= unchecked((uint)(u.AttackTargetId * SimulationConst.HashPrime3));
                hash = (hash << 5) | (hash >> 27);
            }
            return hash;
        }

        public string DescribeState()
        {
            var sb = new StringBuilder();
            sb.Append($"units={_units.Count} nextId={_nextUnitId}");
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                sb.Append($" [#{u.Id} p{u.OwnerPlayerId} ({u.Xmm},{u.Zmm}) hp={u.Hp}]");
            }
            return sb.ToString();
        }

        public void WriteSnapshot(SnapshotWriter w)
        {
            w.Int(nameof(_nextUnitId), _nextUnitId);
            w.Int("Count", _units.Count);
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                w.Int("Id", u.Id);
                w.Int("Owner", u.OwnerPlayerId);
                w.Int("Xmm", u.Xmm);
                w.Int("Zmm", u.Zmm);
                w.Int("TX", u.TargetXmm);
                w.Int("TZ", u.TargetZmm);
                w.Bool("Moving", u.HasMoveTarget);
                w.Int("Hp", u.Hp);
                w.Int("Atk", u.AttackTargetId);
            }
        }

        public void ReadSnapshot(SnapshotReader r)
        {
            _nextUnitId = r.Int();
            int count = r.Int();
            _units.Clear();
            for (int i = 0; i < count; i++)
            {
                _units.Add(new Unit
                {
                    Id = r.Int(),
                    OwnerPlayerId = r.Int(),
                    Xmm = r.Int(),
                    Zmm = r.Int(),
                    TargetXmm = r.Int(),
                    TargetZmm = r.Int(),
                    HasMoveTarget = r.Bool(),
                    Hp = r.Int(),
                    AttackTargetId = r.Int()
                });
            }
        }
    }

    internal sealed class MiniMoveHandler : CommandHandlerBase<MoveCommand>
    {
        private readonly MiniUnitSystem _units;
        public override CommandType TargetType => CommandType.Move;
        public MiniMoveHandler(MiniUnitSystem units) => _units = units;
        protected override void ExecuteTyped(MoveCommand cmd, int tick) => _units.IssueMove(cmd.PlayerId, cmd.UnitIds, cmd.TargetX, cmd.TargetZ);
    }

    internal sealed class MiniAttackHandler : CommandHandlerBase<AttackCommand>
    {
        private readonly MiniUnitSystem _units;
        public override CommandType TargetType => CommandType.Attack;
        public MiniAttackHandler(MiniUnitSystem units) => _units = units;
        protected override void ExecuteTyped(AttackCommand cmd, int tick) => _units.IssueAttack(cmd.PlayerId, cmd.UnitIds, cmd.TargetEntityId);
    }

    internal sealed class MiniTrainHandler : CommandHandlerBase<TrainCommand>
    {
        private readonly MiniUnitSystem _units;
        public override CommandType TargetType => CommandType.Train;
        public MiniTrainHandler(MiniUnitSystem units) => _units = units;
        protected override void ExecuteTyped(TrainCommand cmd, int tick)
        {
            int baseX = cmd.PlayerId * 10_000 + cmd.UnitTypeId * 1_000;
            _units.SpawnUnit(cmd.PlayerId, baseX, 0, 100);
        }
    }

    internal sealed class MiniCustomHandler : CommandHandlerBase<CustomCommand>
    {
        private readonly MiniUnitSystem _units;
        public override CommandType TargetType => CommandType.Custom;
        public MiniCustomHandler(MiniUnitSystem units) => _units = units;
        protected override void ExecuteTyped(CustomCommand cmd, int tick)
        {
            // SubType 1 = 힐 버프 예시
            if (cmd.SubType == 1 && cmd.UnitIds != null)
            {
                for (int i = 0; i < cmd.UnitIds.Length; i++)
                {
                    var u = _units.FindUnit(cmd.UnitIds[i]);
                    if (u != null && u.OwnerPlayerId == cmd.PlayerId && u.Hp > 0)
                        u.Hp += 15;
                }
            }
        }
    }
}
