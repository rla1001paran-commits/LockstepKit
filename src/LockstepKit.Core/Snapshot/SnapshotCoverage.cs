using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

namespace LockstepKit.Core.Snapshot
{
    /// <summary>
    /// 스냅샷 누락 검사 유틸리티 (진단 전용).
    /// <see cref="SnapshotWriter.Audit"/>에 기록된 필드와 타입의 인스턴스 필드를 대조해
    /// 직렬화하지도 않았고 <see cref="SnapshotSkipAttribute"/>도 없는 필드를 찾아냅니다.
    /// </summary>
    public static class SnapshotCoverage
    {
        /// <returns>누락 필드가 없으면 null, 있으면 보고 문자열.</returns>
        public static string Check(Dictionary<Type, HashSet<string>> audit)
        {
            if (audit == null) return null;

            StringBuilder sb = null;
            int missingTotal = 0;

            foreach (var kv in audit)
            {
                Type type = kv.Key;
                HashSet<string> written = kv.Value;

                for (Type cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    var fields = cur.GetFields(
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

                    for (int i = 0; i < fields.Length; i++)
                    {
                        FieldInfo f = fields[i];
                        if (f.GetCustomAttribute<SnapshotSkipAttribute>() != null) continue;

                        string name = PropertyNameOf(f.Name);
                        if (written.Contains(name)) continue;

                        if (sb == null) sb = new StringBuilder(512);
                        sb.Append("\n  ").Append(cur.Name).Append('.').Append(name)
                          .Append(" (").Append(f.FieldType.Name).Append(')');
                        missingTotal++;
                    }
                }
            }

            if (sb == null) return null;
            return $"[SnapshotCoverage] 누락 필드 {missingTotal}개 — WriteSnapshot에 추가하거나 [SnapshotSkip(\"이유\")]를 붙이세요:" + sb;
        }

        private static string PropertyNameOf(string fieldName)
        {
            if (fieldName.Length > 0 && fieldName[0] == '<')
            {
                int end = fieldName.IndexOf('>');
                if (end > 1) return fieldName.Substring(1, end - 1);
            }
            return fieldName;
        }
    }
}
