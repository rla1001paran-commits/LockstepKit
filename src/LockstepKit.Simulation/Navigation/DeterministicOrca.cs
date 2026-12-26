using System;
using System.Collections.Generic;
using LockstepKit.Core;

namespace LockstepKit.Simulation.Navigation
{
    /// <summary>ORCA 국소 회피 에이전트 입력 (단위: 위치·반지름 = mm, 속도 = mm/틱).</summary>
    public struct OrcaAgent
    {
        public int Id;
        public int X;
        public int Y;
        public int Vx;
        public int Vy;
        public int PrefVx;
        public int PrefVy;
        public int Radius;
        public int MaxSpeed;
    }

    /// <summary>
    /// 순수 정수(부동소수점 0) 2D ORCA(Optimal Reciprocal Collision Avoidance) 국소 회피 솔버.
    /// <para>
    /// - A*/FlowField 경로 추종 속도를 <c>PrefVx, PrefVy</c>로 넘기면, 이웃 유닛과 충돌하지 않으면서
    ///   희망 속도에 가장 가까운 결정론적 속도 <c>(outVx, outVy)</c>를 계산합니다.<br/>
    /// - 모든 연산이 <c>long</c> 정수 + <see cref="DeterministicMath.ISqrt(long)"/>로 수행되어
    ///   플랫폼 간 완벽한 결정론과 0-GC(버퍼 재사용)를 보장합니다.
    /// </para>
    /// </summary>
    public sealed class DeterministicOrca
    {
        private const long DirScale = 1024; // 단위 방향 벡터 스케일

        private struct OrcaLine
        {
            public long Px; // 점 X (mm/tick)
            public long Py; // 점 Y (mm/tick)
            public long Dx; // 정규화 방향 X (DirScale)
            public long Dy; // 정규화 방향 Y (DirScale)
        }

        private readonly List<OrcaLine> _lines = new List<OrcaLine>(16);

        /// <summary>충돌 예측 시간 범위(틱 단위, 기본 16틱 = 0.8초 @ 20Hz).</summary>
        public int TimeHorizonTicks { get; set; } = 16;

        /// <summary>최대 고려 이웃 수 (성능 상한).</summary>
        public int MaxNeighbors { get; set; } = 10;

        /// <summary>
        /// <paramref name="self"/> 에이전트에 대해 <paramref name="neighbors"/>를 회피하는
        /// 결정론적 최적 속도(<paramref name="outVx"/>, <paramref name="outVy"/>)를 계산합니다.
        /// </summary>
        public void ComputeVelocity(
            in OrcaAgent self,
            IReadOnlyList<OrcaAgent> neighbors,
            out int outVx,
            out int outVy)
        {
            if (self.MaxSpeed <= 0 || neighbors == null || neighbors.Count == 0)
            {
                ClampSpeed(self.PrefVx, self.PrefVy, self.MaxSpeed, out outVx, out outVy);
                return;
            }

            _lines.Clear();
            int tau = Math.Max(1, TimeHorizonTicks);
            int limit = Math.Min(neighbors.Count, MaxNeighbors);

            for (int i = 0; i < limit; i++)
            {
                OrcaAgent other = neighbors[i];
                if (other.Id == self.Id) continue;

                long relPosX = (long)other.X - self.X;
                long relPosY = (long)other.Y - self.Y;
                long relVelX = (long)self.Vx - other.Vx;
                long relVelY = (long)self.Vy - other.Vy;
                long distSq = relPosX * relPosX + relPosY * relPosY;
                long combinedRadius = (long)self.Radius + other.Radius;
                long combinedRadiusSq = combinedRadius * combinedRadius;

                long ux, uy;
                long dirX, dirY;

                if (distSq > combinedRadiusSq)
                {
                    // 비충돌 상태: 속도 장애물(VO) 원뿔에 대한 최근접 벡터 u 계산
                    long wx = relVelX - (relPosX / tau);
                    long wy = relVelY - (relPosY / tau);
                    long wLenSq = wx * wx + wy * wy;
                    long dotProduct1 = wx * relPosX + wy * relPosY;

                    if (dotProduct1 < 0 && dotProduct1 * dotProduct1 > combinedRadiusSq * wLenSq)
                    {
                        // 절단 원(cutoff circle)에 투영
                        long wLen = DeterministicMath.ISqrt(wLenSq);
                        if (wLen <= 0) continue;
                        long unitWx = (wx * DirScale) / wLen;
                        long unitWy = (wy * DirScale) / wLen;
                        dirX = unitWy;
                        dirY = -unitWx;
                        long delta = (combinedRadius / tau) - wLen;
                        ux = (unitWx * delta) / DirScale;
                        uy = (unitWy * delta) / DirScale;
                    }
                    else
                    {
                        // VO 좌/우 변(leg)에 투영
                        long leg = DeterministicMath.ISqrt(distSq - combinedRadiusSq);
                        if (Det(relPosX, relPosY, wx, wy) > 0)
                        {
                            // 좌측 변
                            dirX = ((relPosX * leg - relPosY * combinedRadius) * DirScale) / distSq;
                            dirY = ((relPosX * combinedRadius + relPosY * leg) * DirScale) / distSq;
                        }
                        else
                        {
                            // 우측 변
                            dirX = -((relPosX * leg + relPosY * combinedRadius) * DirScale) / distSq;
                            dirY = -((-relPosX * combinedRadius + relPosY * leg) * DirScale) / distSq;
                        }

                        long dirLen = DeterministicMath.Length(dirX, dirY);
                        if (dirLen <= 0) continue;
                        dirX = (dirX * DirScale) / dirLen;
                        dirY = (dirY * DirScale) / dirLen;

                        long dot2 = (relVelX * dirX + relVelY * dirY) / DirScale;
                        ux = (dot2 * dirX) / DirScale - relVelX;
                        uy = (dot2 * dirY) / DirScale - relVelY;
                    }
                }
                else
                {
                    // 이미 겹친 상태: 1틱 내 분리되도록 강한 반평면 생성
                    long dist = DeterministicMath.ISqrt(distSq);
                    long nx, ny;
                    if (dist > 0)
                    {
                        nx = -(relPosX * DirScale) / dist;
                        ny = -(relPosY * DirScale) / dist;
                    }
                    else
                    {
                        // 완전 동일 좌표: ID 기반 결정론적 분리 방향
                        int angle = ((self.Id * 137) ^ (other.Id * 53)) & DeterministicMath.AngleMask;
                        nx = DeterministicMath.Cos(angle);
                        ny = DeterministicMath.Sin(angle);
                    }
                    long pen = combinedRadius - dist;
                    long push = Math.Max(1, pen / 2);
                    ux = (nx * push) / DirScale - relVelX;
                    uy = (ny * push) / DirScale - relVelY;
                    dirX = ny;
                    dirY = -nx;
                }

                // 상호 회피 분담(50%): p = v_self + 0.5 * u
                _lines.Add(new OrcaLine
                {
                    Px = self.Vx + (ux / 2),
                    Py = self.Vy + (uy / 2),
                    Dx = dirX,
                    Dy = dirY,
                });
            }

            if (_lines.Count == 0)
            {
                ClampSpeed(self.PrefVx, self.PrefVy, self.MaxSpeed, out outVx, out outVy);
                return;
            }

            long resX = self.PrefVx;
            long resY = self.PrefVy;
            ClampSpeedLong(ref resX, ref resY, self.MaxSpeed);

            int failLine = LinearProgram2(_lines, self.MaxSpeed, self.PrefVx, self.PrefVy, ref resX, ref resY);
            if (failLine < _lines.Count)
            {
                // 해가 비어있는 밀집 상황: 위반 깊이를 최소화하는 최선 속도 선택
                LinearProgram3(_lines, failLine, self.MaxSpeed, ref resX, ref resY);
            }

            ClampSpeedLong(ref resX, ref resY, self.MaxSpeed);
            outVx = (int)resX;
            outVy = (int)resY;
        }

        private static bool LinearProgram1(List<OrcaLine> lines, int lineNo, long radius, long optX, long optY, bool directionOpt, ref long resX, ref long resY)
        {
            OrcaLine line = lines[lineNo];
            long dot = (line.Px * line.Dx + line.Py * line.Dy) / DirScale;
            long pLenSq = line.Px * line.Px + line.Py * line.Py;
            long discriminant = dot * dot + radius * radius - pLenSq;
            if (discriminant < 0) return false;

            long sqrtDisc = DeterministicMath.ISqrt(discriminant);
            long tLeft = -dot - sqrtDisc;
            long tRight = -dot + sqrtDisc;

            for (int i = 0; i < lineNo; i++)
            {
                OrcaLine prev = lines[i];
                long denom = Det(line.Dx, line.Dy, prev.Dx, prev.Dy);
                long numer = Det(prev.Dx, prev.Dy, line.Px - prev.Px, line.Py - prev.Py);

                if (denom == 0)
                {
                    if (numer < 0) return false;
                    continue;
                }

                // t = numer / denom (DirScale 보정: numer는 DirScale*mm, denom은 DirScale*DirScale)
                long t = (numer * DirScale) / denom;
                if (denom >= 0) tRight = Math.Min(tRight, t);
                else tLeft = Math.Max(tLeft, t);

                if (tLeft > tRight) return false;
            }

            long tOpt;
            if (directionOpt)
            {
                tOpt = (optX * line.Dx + optY * line.Dy) >= 0 ? tRight : tLeft;
            }
            else
            {
                tOpt = ((optX - line.Px) * line.Dx + (optY - line.Py) * line.Dy) / DirScale;
                if (tOpt < tLeft) tOpt = tLeft;
                else if (tOpt > tRight) tOpt = tRight;
            }

            resX = line.Px + (tOpt * line.Dx) / DirScale;
            resY = line.Py + (tOpt * line.Dy) / DirScale;
            return true;
        }

        private static int LinearProgram2(List<OrcaLine> lines, long radius, long optX, long optY, ref long resX, ref long resY)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                OrcaLine l = lines[i];
                if (Det(l.Dx, l.Dy, l.Px - resX, l.Py - resY) > 0)
                {
                    long tempX = resX, tempY = resY;
                    if (!LinearProgram1(lines, i, radius, optX, optY, false, ref resX, ref resY))
                    {
                        resX = tempX;
                        resY = tempY;
                        return i;
                    }
                }
            }
            return lines.Count;
        }

        private static void LinearProgram3(List<OrcaLine> lines, int beginLine, long radius, ref long resX, ref long resY)
        {
            long distance = 0;
            for (int i = beginLine; i < lines.Count; i++)
            {
                OrcaLine li = lines[i];
                long violation = Det(li.Dx, li.Dy, li.Px - resX, li.Py - resY) / DirScale;
                if (violation > distance)
                {
                    // 위반을 줄이는 방향(반평면 법선)으로 단순 투영 보정 (경량 · O(N))
                    long nx = -li.Dy;
                    long ny = li.Dx;
                    long step = violation - distance;
                    resX += (nx * step) / DirScale;
                    resY += (ny * step) / DirScale;
                    ClampSpeedLong(ref resX, ref resY, radius);
                    distance = violation;
                }
            }
        }

        private static long Det(long ax, long ay, long bx, long by) => ax * by - ay * bx;

        private static void ClampSpeed(long vx, long vy, long maxSpeed, out int ox, out int oy)
        {
            ClampSpeedLong(ref vx, ref vy, maxSpeed);
            ox = (int)vx;
            oy = (int)vy;
        }

        private static void ClampSpeedLong(ref long vx, ref long vy, long maxSpeed)
        {
            long sq = vx * vx + vy * vy;
            long maxSq = maxSpeed * maxSpeed;
            if (sq > maxSq && sq > 0)
            {
                long len = DeterministicMath.ISqrt(sq);
                if (len > 0)
                {
                    vx = (vx * maxSpeed) / len;
                    vy = (vy * maxSpeed) / len;
                }
            }
        }
    }
}
