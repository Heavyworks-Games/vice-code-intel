using System;
using System.Collections.Generic;
using System.Linq;

// A stand-in for the few Unity types the checks know about (the real ones come from UnityEngine.dll).
namespace UnityEngine
{
    public class Object
    {
        public static void Destroy(Object o) { }
    }

    public class Component : Object
    {
        public T GetComponent<T>() => default!;
    }

    public class Behaviour : Component { }

    public class MonoBehaviour : Behaviour { }

    public static class Debug
    {
        public static void Log(object message) { }
    }
}

namespace Shop.Game
{
    using UnityEngine;

    public sealed class Ticker : MonoBehaviour
    {
        public int Speed;
        int _frames;
        readonly List<int> _seen = new();
        readonly Pool _pool = new();
        List<string>? _names;

        void Update()
        {
            _frames++;
            Step();
            _pool.Touch();
        }

        void Step()
        {
            var fast = _seen.Where(x => x > Speed).ToList();
            var label = "frame " + _frames + " " + fast.Count;
            var wallet = GetComponent<IWallet>();
            Debug.Log(label);
            if (_names == null) _names = new List<string>();
        }

        public void OnButton() { }

        void Forgotten() { }
    }

    public sealed class Pool : IDisposable
    {
        int _written;

        public void Touch() => _written = 1;

        public void Dispose() { }
    }

    public static class Drift
    {
        public static float Half(float x) => x * 0.5f;
    }
}
