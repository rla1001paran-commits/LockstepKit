using System;

namespace LockstepKit.Core
{
    /// <summary>
    /// Pure C# 싱글톤 기반 클래스 (CRTP).
    /// </summary>
    public abstract class SingletonCore<T> where T : SingletonCore<T>, new()
    {
        private static T _instance;
        private static readonly object _lock = new object();

        public static T Instance
        {
            get
            {
                if (_instance == null)
                {
                    lock (_lock)
                    {
                        if (_instance == null)
                        {
                            _instance = new T();
                            _instance.OnInitialize();
                        }
                    }
                }
                return _instance;
            }
        }

        public static bool HasInstance => _instance != null;

        protected virtual void OnInitialize() { }
        protected virtual void OnReset() { }

        public static void ResetInstance()
        {
            lock (_lock)
            {
                if (_instance != null)
                {
                    _instance.OnReset();
                    _instance = null;
                }
            }
        }
    }
}
