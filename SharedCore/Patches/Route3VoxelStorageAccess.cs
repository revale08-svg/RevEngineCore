using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Sandbox.Engine.Voxels;
using VRage.Library;
using VRage.Library.Collections;

namespace Revale.Core.Layer2
{
    // Bind the private SE 1.211 layout once. Per-leaf reads do not box native array wrappers
    // or allocate reflection arguments; the same layout feeds the profiler and compactor.
    internal sealed class Route3VoxelStorageAccess
    {
        internal static readonly Lazy<Route3VoxelStorageAccess> Instance =
            new Lazy<Route3VoxelStorageAccess>(() => new Route3VoxelStorageAccess());

        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        internal readonly Type DictionaryType;
        internal readonly Type MicroLeafType;
        internal readonly Type ProviderLeafType;
        internal readonly Func<MyOctreeStorage, IDictionary> ContentLeaves, MaterialLeaves;
        internal readonly Func<object, object> NodesForLeaf;
        internal readonly Func<object, VoxelDictionaryLayout> ReadLayout;

        private Route3VoxelStorageAccess()
        {
            var octree = typeof(MyOctreeStorage);
            var asm = octree.Assembly;
            string prefix = octree.Namespace + ".";
            MicroLeafType = asm.GetType(prefix + "MyMicroOctreeLeaf", true);
            ProviderLeafType = asm.GetType(prefix + "MyProviderLeaf", true);
            var sparse = asm.GetType(prefix + "MySparseOctree", true);
            var node = asm.GetType(prefix + "MyOctreeNode", true);
            var leafInterface = asm.GetType(prefix + "IMyOctreeLeafNode", true);
            var leaves = typeof(Dictionary<,>).MakeGenericType(typeof(ulong), leafInterface);
            DictionaryType = typeof(NativeDictionary<,>).MakeGenericType(typeof(uint), node);
            ContentLeaves = CreateReader<MyOctreeStorage, IDictionary>(octree, "m_contentLeaves", leaves);
            MaterialLeaves = CreateReader<MyOctreeStorage, IDictionary>(octree, "m_materialLeaves", leaves);

            var leaf = Expression.Parameter(typeof(object));
            var tree = Expression.Field(Expression.Convert(leaf, MicroLeafType), Field(MicroLeafType, "m_octree", sparse));
            var nodes = Expression.Field(tree, Field(sparse, "m_nodes", DictionaryType));
            NodesForLeaf = Expression.Lambda<Func<object, object>>(Expression.Convert(nodes, typeof(object)), leaf).Compile();

            var input = Expression.Parameter(typeof(object));
            var dictionary = Expression.Convert(input, DictionaryType);
            var occupied = Expression.Field(dictionary, Field(DictionaryType, "count", typeof(int)));
            var entries = Expression.Field(dictionary, Field(DictionaryType, "entries"));
            var buckets = Expression.Field(dictionary, Field(DictionaryType, "buckets"));
            var entryLength = Expression.Field(entries, Field(entries.Type, "Length", typeof(int)));
            var bucketLength = Expression.Field(buckets, Field(buckets.Type, "Length", typeof(int)));
            var ctor = typeof(VoxelDictionaryLayout).GetConstructor(new[]
                { typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int) });
            var layout = Expression.New(ctor, occupied, Expression.Property(dictionary, "Count"),
                entryLength, bucketLength, ArrayBytes(entries), ArrayBytes(buckets));
            ReadLayout = Expression.Lambda<Func<object, VoxelDictionaryLayout>>(layout, input).Compile();
        }

        private static Expression ArrayBytes(MemberExpression memory)
        {
            var property = memory.Type.GetProperty("Array", Fields);
            if (property?.PropertyType != typeof(NativeArray))
                throw new MissingMemberException(memory.Type.FullName, "Array");
            var array = Expression.Variable(typeof(NativeArray));
            return Expression.Block(new[] { array }, Expression.Assign(array, Expression.Property(memory, property)),
                Expression.Condition(Expression.ReferenceEqual(array, Expression.Constant(null, typeof(NativeArray))),
                    Expression.Constant(0), Expression.Field(array, nameof(NativeArray.Size))));
        }

        internal static FieldInfo Field(Type owner, string name, Type expected = null)
        {
            var field = owner.GetField(name, Fields);
            if (field == null || (expected != null && field.FieldType != expected))
                throw new MissingFieldException(owner.FullName, name);
            return field;
        }

        internal static Func<T, TResult> CreateReader<T, TResult>(Type owner, string name, Type expected = null)
        {
            var input = Expression.Parameter(typeof(T));
            var field = Expression.Field(Expression.Convert(input, owner), Field(owner, name, expected));
            return Expression.Lambda<Func<T, TResult>>(Expression.Convert(field, typeof(TResult)), input).Compile();
        }
    }
}
