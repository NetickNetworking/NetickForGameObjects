using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using static Netick.Unity.NetickUtils;

namespace Netick.Unity
{
    internal sealed class LocalRigidbodies
    {
        private interface ILocalBody<TBody> where TBody : Component
        {
            TBody Body { get; }
            void Settle();
            void Sample();
            void Draw(float alpha);
            void Freeze();
            void Release();
        }

        private struct Body3D : ILocalBody<Rigidbody>
        {
            public Rigidbody Body { get; set; }
            private Vector3    _position, _velocity, _angular, _from, _to;
            private Quaternion _rotation, _fromRotation, _toRotation;
            private bool       _frozen, _drawn, _sampled;

            private bool Live => Body != null && Body.gameObject.activeInHierarchy;

            public void Settle()
            {
                if (_drawn && Body != null)
                    Body.transform.SetPositionAndRotation(_to, _toRotation);
                _drawn = false;
            }

            public void Sample()
            {
                if (!Live)
                    return;
                (Vector3 p, Quaternion r)    = (Body.position, Body.rotation);
                _from                        = _sampled ? _to : p;
                _fromRotation                = _sampled ? _toRotation : r;
                (_to, _toRotation, _sampled) = (p, r, true);
            }

            public void Draw(float alpha)
            {
                if (!_sampled || !Live || Body.isKinematic || Body.IsSleeping())
                    return;
                Body.transform.SetPositionAndRotation(Vector3.LerpUnclamped(_from, _to, alpha), Quaternion.SlerpUnclamped(_fromRotation, _toRotation, alpha));
                _drawn = true;
            }

            public void Freeze()
            {
                if (_frozen || !Live || Body.isKinematic)
                    return;
                (_position, _rotation, _velocity, _angular, _frozen) = (Body.position, Body.rotation, Body.LinearVelocity(), Body.angularVelocity, true);
                Body.isKinematic                                     = true;
            }

            public void Release()
            {
                if (!_frozen)
                    return;
                _frozen = false;
                if (Body == null)
                    return;
                (Body.isKinematic, Body.position, Body.rotation, Body.angularVelocity) = (false, _position, _rotation, _angular);
                Body.SetLinearVelocity(_velocity);
            }
        }

        private struct Body2D : ILocalBody<Rigidbody2D>
        {
            public Rigidbody2D Body { get; set; }
            private Vector2 _position, _velocity, _from, _to;
            private float   _rotation, _angular, _fromRotation, _toRotation;
            private bool    _frozen, _drawn, _sampled;

            private bool Live => Body != null && Body.gameObject.activeInHierarchy;

            public void Settle()
            {
                if (_drawn && Body != null)
                    Body.transform.SetPositionAndRotation(new Vector3(_to.x, _to.y, Body.transform.position.z), Quaternion.Euler(0f, 0f, _toRotation));
                _drawn = false;
            }

            public void Sample()
            {
                if (!Live)
                    return;
                (Vector2 p, float r)         = (Body.position, Body.rotation);
                _from                        = _sampled ? _to : p;
                _fromRotation                = _sampled ? _toRotation : r;
                (_to, _toRotation, _sampled) = (p, r, true);
            }

            public void Draw(float alpha)
            {
                if (!_sampled || !Live || Body.bodyType != RigidbodyType2D.Dynamic || Body.IsSleeping())
                    return;
                Transform t = Body.transform;
                Vector2   p = Vector2.LerpUnclamped(_from, _to, alpha);
                t.SetPositionAndRotation(new Vector3(p.x, p.y, t.position.z), Quaternion.Euler(0f, 0f, Mathf.LerpAngle(_fromRotation, _toRotation, alpha)));
                _drawn = true;
            }

            public void Freeze()
            {
                if (_frozen || !Live || Body.bodyType != RigidbodyType2D.Dynamic)
                    return;
                (_position, _rotation, _velocity, _angular, _frozen) = (Body.position, Body.rotation, Body.LinearVelocity(), Body.angularVelocity, true);
                Body.bodyType                                        = RigidbodyType2D.Kinematic;
            }

            public void Release()
            {
                if (!_frozen)
                    return;
                _frozen = false;
                if (Body == null)
                    return;
                (Body.bodyType, Body.position, Body.rotation, Body.angularVelocity) = (RigidbodyType2D.Dynamic, _position, _rotation, _angular);
                Body.SetLinearVelocity(_velocity);
            }
        }

        private sealed class Bodies<T, TBody> where T : struct, ILocalBody<TBody> where TBody : Component
        {
            private T[]                             _items = new T[8];
            private int                             _count;
            private readonly Dictionary<TBody, int> _at    = new(ByReference<TBody>.Comparer);

            public void Track(T body)
            {
                if (body.Body == null || _at.ContainsKey(body.Body))
                    return;
                if (_count == _items.Length)
                    Array.Resize(ref _items, _count * 2);
                _at[body.Body]   = _count;
                _items[_count++] = body;
            }

            public void Detach(TBody body)
            {
                if (body is null || !_at.TryGetValue(body, out int i))
                    return;
                _items[i].Settle();
                _items[i].Release();
                RemoveAt(i);
            }

            private void RemoveAt(int i)
            {
                _at.Remove(_items[i].Body);
                _items[i]      = _items[--_count];
                _items[_count] = default;
                if (i < _count)
                    _at[_items[i].Body] = i;
            }

            public void Settle()
            {
                for (int i = _count - 1; i >= 0; i--)
                    if (_items[i].Body == null)
                        RemoveAt(i);
                for (int i = 0; i < _count; i++)
                    _items[i].Settle();
            }

            public void Sample()
            {
                for (int i = 0; i < _count; i++)
                    _items[i].Sample();
            }

            public void Draw(float alpha)
            {
                for (int i = 0; i < _count; i++)
                    _items[i].Draw(alpha);
            }

            public void Freeze()
            {
                for (int i = 0; i < _count; i++)
                    _items[i].Freeze();
            }

            public void Release()
            {
                for (int i = 0; i < _count; i++)
                    _items[i].Release();
            }

            public int Count { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _count; }

            public void Clear()
            {
                Settle();
                Release();
                Array.Clear(_items, 0, _count);
                _count = 0;
                _at.Clear();
            }
        }

        private readonly NetworkSandbox              _sb;
        private readonly Bodies<Body3D, Rigidbody>   _bodies3D = new();
        private readonly Bodies<Body2D, Rigidbody2D> _bodies2D = new();

        internal LocalRigidbodies(NetworkSandbox sandbox) => _sb = sandbox;

        public bool HasAny { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _bodies3D.Count > 0 || _bodies2D.Count > 0; }

        public void Attach(Rigidbody body)
        {
            if (_sb.PhysicsType == PhysicsType.Physics3D && body != null && body.GetComponent<NetworkRigidbody>() == null)
                _bodies3D.Track(new Body3D { Body = body });
        }

        public void Attach(Rigidbody2D body)
        {
            if (_sb.PhysicsType == PhysicsType.Physics2D && body != null && body.GetComponent<NetworkRigidbody2D>() == null)
                _bodies2D.Track(new Body2D { Body = body });
        }

        public void Detach(Rigidbody body)   => _bodies3D.Detach(body);
        public void Detach(Rigidbody2D body) => _bodies2D.Detach(body);

        public void AttachOf(NetworkObject no)
        {
            if (_sb.PhysicsType == PhysicsType.Physics3D)
            {
                Rigidbody[] cached = no.LocalBodies3D;
                if (cached == null)
                {
                    List<Rigidbody> bodies = Scratch<Rigidbody>.List;
                    no.GetComponentsInChildren(true, bodies);
                    int count = 0;
                    for (int i = 0; i < bodies.Count; i++)
                        if (bodies[i] != null && bodies[i].GetComponent<NetworkRigidbody>() == null)
                            bodies[count++] = bodies[i];
                    cached = no.LocalBodies3D = count == 0 ? Array.Empty<Rigidbody>() : CopyRange(bodies, count);
                    bodies.Clear();
                }

                for (int i = 0; i < cached.Length; i++)
                    if (cached[i] != null)
                        _bodies3D.Track(new Body3D { Body = cached[i] });
            }
            else if (_sb.PhysicsType == PhysicsType.Physics2D)
            {
                Rigidbody2D[] cached = no.LocalBodies2D;
                if (cached == null)
                {
                    List<Rigidbody2D> bodies = Scratch<Rigidbody2D>.List;
                    no.GetComponentsInChildren(true, bodies);
                    int count = 0;
                    for (int i = 0; i < bodies.Count; i++)
                        if (bodies[i] != null && bodies[i].GetComponent<NetworkRigidbody2D>() == null)
                            bodies[count++] = bodies[i];
                    cached = no.LocalBodies2D = count == 0 ? Array.Empty<Rigidbody2D>() : CopyRange(bodies, count);
                    bodies.Clear();
                }

                for (int i = 0; i < cached.Length; i++)
                    if (cached[i] != null)
                        _bodies2D.Track(new Body2D { Body = cached[i] });
            }
        }

        public void DetachOf(NetworkObject no)
        {
            if (_sb.PhysicsType == PhysicsType.Physics3D)
            {
                Rigidbody[] cached = no.LocalBodies3D;
                for (int i = 0; cached != null && i < cached.Length; i++)
                    if (cached[i] is not null)
                        _bodies3D.Detach(cached[i]);
            }
            else if (_sb.PhysicsType == PhysicsType.Physics2D)
            {
                Rigidbody2D[] cached = no.LocalBodies2D;
                for (int i = 0; cached != null && i < cached.Length; i++)
                    if (cached[i] is not null)
                        _bodies2D.Detach(cached[i]);
            }
        }

        private static T[] CopyRange<T>(List<T> list, int count)
        {
            var result = new T[count];
            list.CopyTo(0, result, 0, count);
            return result;
        }

        public void AttachOf(GameObject go)
        {
            if (_sb.PhysicsType == PhysicsType.Physics3D)
            {
                List<Rigidbody> bodies = Scratch<Rigidbody>.List;
                go.GetComponentsInChildren(true, bodies);
                for (int i = 0; i < bodies.Count; i++)
                    Attach(bodies[i]);
                bodies.Clear();
            }
            else if (_sb.PhysicsType == PhysicsType.Physics2D)
            {
                List<Rigidbody2D> bodies = Scratch<Rigidbody2D>.List;
                go.GetComponentsInChildren(true, bodies);
                for (int i = 0; i < bodies.Count; i++)
                    Attach(bodies[i]);
                bodies.Clear();
            }
        }

        public void DetachOf(GameObject go)
        {
            List<Rigidbody> bodies3D = Scratch<Rigidbody>.List;
            go.GetComponentsInChildren(true, bodies3D);
            for (int i = 0; i < bodies3D.Count; i++)
                Detach(bodies3D[i]);
            bodies3D.Clear();
            List<Rigidbody2D> bodies2D = Scratch<Rigidbody2D>.List;
            go.GetComponentsInChildren(true, bodies2D);
            for (int i = 0; i < bodies2D.Count; i++)
                Detach(bodies2D[i]);
            bodies2D.Clear();
        }

        /// <summary>Before physics reads any transform: put the bodies that were drawn interpolated back where physics left them.</summary>
        public void Settle()
        {
            _bodies3D.Settle();
            _bodies2D.Settle();
        }

        public void Sample()
        {
            if (!_sb.InterpolateLocalRigidbodies)
                return;
            _bodies3D.Sample();
            _bodies2D.Sample();
        }

        public void Draw(float alpha)
        {
            if (!_sb.InterpolateLocalRigidbodies)
                return;
            _bodies3D.Draw(alpha);
            _bodies2D.Draw(alpha);
        }

        public void Freeze()
        {
            _bodies3D.Freeze();
            _bodies2D.Freeze();
        }

        public void Release()
        {
            _bodies3D.Release();
            _bodies2D.Release();
        }

        public void Clear()
        {
            _bodies3D.Clear();
            _bodies2D.Clear();
        }
    }
}
