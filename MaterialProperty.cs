using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using UnityEngine;

namespace Bag
{
    public readonly struct MaterialProperty
    {
        public struct Set
        {
            public struct ReadOnly
            {
                public NativeArray<MaterialProperty>.ReadOnly Data;
                public int Hash;
            }

            public NativeArray<MaterialProperty> Data;
            public int Hash;

            public ReadOnly AsReadOnly()
            {
                return new ReadOnly { Data = Data.AsReadOnly(), Hash = Hash };
            }
        }

        public struct Cache
        {
            public NativeArray<DynamicComponentTypeHandle> Handles;
            private UnsafeHashMap<EntityArchetype, Set> m_Properties;

            public Cache(EntityManager entityManager)
            {
                Handles = new NativeArray<DynamicComponentTypeHandle>(s_PropertyTypes.Count, Allocator.Persistent);
                for (int i = 0; i < s_PropertyTypes.Count; i++)
                {
                    Handles[i] = entityManager.GetDynamicComponentTypeHandle(ComponentType.ReadOnly(s_PropertyTypes[i]));
                }

                m_Properties = new(8, Allocator.Persistent);
            }

            public void Dispose()
            {
                if (Handles.IsCreated)
                {
                    Handles.Dispose();
                }

                if (m_Properties.IsCreated)
                {
                    foreach (var kv in m_Properties)
                    {
                        kv.Value.Data.Dispose();
                    }

                    m_Properties.Dispose();
                }
            }

            struct PropertyComparer : IComparer<MaterialProperty>
            {
                public int Compare(MaterialProperty x, MaterialProperty y)
                {
                    return x.Name.CompareTo(y.Name);
                }
            }

            public Set.ReadOnly GetProperty(EntityArchetype archetype)
            {
                if (m_Properties.TryGetValue(archetype, out var result))
                {
                    return result.AsReadOnly();
                }

                var types = archetype.GetComponentTypes(Allocator.Temp);

                int count = 0;
                foreach (var type in types)
                {
                    if (s_TypeToProperty.Data.ContainsKey(type.TypeIndex))
                        count++;
                }
                Debug.Assert(count <= Capacity);

                var properties = new NativeArray<MaterialProperty>(count, Allocator.Persistent);
                var index = 0;
                foreach (var type in types)
                {
                    if (s_TypeToProperty.Data.TryGetValue(type.TypeIndex, out MaterialProperty property))
                        properties[index++] = property;
                }
                NativeSortExtension.Sort(properties, new PropertyComparer());

                int hash = 17;
                for (int i = 0; i < properties.Length; i++)
                {
                    hash = hash * 31 + properties[i].Name;
                }

                result = new Set { Data = properties, Hash = hash };
                m_Properties.Add(archetype, result);

                return result.AsReadOnly();
            }
        }

        public const int Capacity = 7;

        private struct TypeToPropertyTag { }
        // use TypeIndex of ComponentType as key, ignore AccessModeType
        static private readonly SharedStatic<UnsafeHashMap<int, MaterialProperty>> s_TypeToProperty = SharedStatic<UnsafeHashMap<int, MaterialProperty>>.GetOrCreate<TypeToPropertyTag>();

        static private List<TypeIndex> s_PropertyTypes = new List<TypeIndex>(8);

        static MaterialProperty()
        {
            // Use reflection to avoid referencing entities.graphics
            Type attributeType = null;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                attributeType = assembly.GetType("Unity.Rendering.MaterialPropertyAttribute");
                if (attributeType != null)
                {
                    break;
                }
            }
            if (attributeType == null)
            {
                throw new InvalidOperationException("Unity.Rendering.MaterialPropertyAttribute not found.");
            }

            var nameProperty = attributeType.GetProperty("Name");

            s_TypeToProperty.Data = new(8, Allocator.Persistent);
            foreach (var typeInfo in TypeManager.AllTypes)
            {
                var type = typeInfo.Type;

                if (typeof(IComponentData).IsAssignableFrom(type) || typeof(IBufferElementData).IsAssignableFrom(type))
                {
                    var attributes = type.GetCustomAttributes(attributeType, false);
                    if (attributes.Length > 0)
                    {
                        var name = (string)nameProperty.GetValue(attributes[0]);
                        if (name.IndexOf("unity_") != -1)
                        {
                            continue;
                        }
                        // MaterialProperty.TypeIndex packs the slot index into the per-world handle array, so the slot and s_PropertyTypes order must stay in lockstep
                        var property = new MaterialProperty(Shader.PropertyToID(name), s_PropertyTypes.Count, UnsafeUtility.SizeOf(type), typeInfo.TypeIndex.IsBuffer);
                        s_PropertyTypes.Add(typeInfo.TypeIndex);
                        s_TypeToProperty.Data.Add(typeInfo.TypeIndex, property);
                    }
                }
            }
        }


        public readonly int Name;

        private readonly int m_Type;
        public int TypeIndex => m_Type >> 9;
        public int TypeSize => m_Type >> 1 & 0xFF;
        public bool TypeIsBuffer => (m_Type & 0x1) != 0;

        public MaterialProperty(int name, int typeIndex, int typeSize, bool typeIsBuffer)
        {
            Name = name;
            m_Type = (typeIndex << 9) | (typeSize << 1) | (typeIsBuffer ? 1 : 0);
        }
    }
}
