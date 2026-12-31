using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using Xunit;

namespace FeatureLoom.Helpers
{
    public class TypeNameHelperTests
    {
        public static IEnumerable<object[]> TestTypes =>
            new List<object[]>
            {
                new object[] { typeof(int) },
                new object[] { typeof(string) },
                new object[] { typeof(DateTime) },
                new object[] { typeof(int[]) },
                new object[] { typeof(string[]) },
                new object[] { typeof(List<int>) },
                new object[] { typeof(List<string>) },
                new object[] { typeof(Dictionary<string, object>) },
                new object[] { typeof(Dictionary<int, List<string>>) },
                new object[] { typeof(List<int>[]) },
                new object[] { typeof(Dictionary<string, object>[]) },
                new object[] { typeof(int[,]) },
                new object[] { typeof(string[,,]) },
                new object[] { typeof(int[][,]) },
                new object[] { typeof(int[,][]) },
                new object[] { typeof(List<int[,]>) },
                new object[] { typeof(Dictionary<string, Dictionary<int, string>>) },
                new object[] { typeof(Dictionary<Dictionary<int, string[,]>, Dictionary<int, List<string>>>[]) },
            };

        [Theory]
        [MemberData(nameof(TestTypes))]
        public void GetSimplifiedTypeName_And_GetTypeFromSimplifiedName_ShouldBeSymmetric(Type type)
        {
            TypeNameHelper typeNameHelper = new TypeNameHelper();

            string simplifiedName = typeNameHelper.GetSimplifiedTypeName(type);
            Assert.NotNull(simplifiedName);

            Type resolvedType = typeNameHelper.GetTypeFromSimplifiedName(simplifiedName);
            Assert.Equal(type, resolvedType);
        }

        [Fact]
        public void GetSimplifiedTypeName_ShouldReturnCorrectNames()
        {
            TypeNameHelper typeNameHelper = new TypeNameHelper();

            Assert.Equal("System.Int32", TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(int)));
            Assert.Equal("System.Collections.Generic.List<System.Int32>", TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(List<int>)));
            Assert.Equal("System.Collections.Generic.Dictionary<System.String, System.Object>", TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(Dictionary<string, object>)));
            Assert.Equal("System.Int32[]", TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(int[])));
            Assert.Equal("System.Collections.Generic.List<System.String>[]", TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(List<string>[])));
            Assert.Equal("System.Int32[,]", TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(int[,])));
            Assert.Equal("System.Int32[,,]", TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(int[,,])));
        }

        [Fact]
        public void GetTypeFromSimplifiedName_ShouldReturnCorrectTypes()
        {
            TypeNameHelper typeNameHelper = new TypeNameHelper();

            Assert.Equal(typeof(int), typeNameHelper.GetTypeFromSimplifiedName("System.Int32"));
            Assert.Equal(typeof(List<int>), typeNameHelper.GetTypeFromSimplifiedName("System.Collections.Generic.List<System.Int32>"));
            Assert.Equal(typeof(Dictionary<string, object>), typeNameHelper.GetTypeFromSimplifiedName("System.Collections.Generic.Dictionary<System.String, System.Object>"));
            Assert.Equal(typeof(int[]), typeNameHelper.GetTypeFromSimplifiedName("System.Int32[]"));
            Assert.Equal(typeof(List<string>[]), typeNameHelper.GetTypeFromSimplifiedName("System.Collections.Generic.List<System.String>[]"));
        }

        [Fact]
        public void GetTypeFromSimplifiedName_ShouldReturnNullForUnknownType()
        {
            TypeNameHelper typeNameHelper = new TypeNameHelper();

            Assert.Null(typeNameHelper.GetTypeFromSimplifiedName("Non.Existent.Type.Name"));
            Assert.Null(typeNameHelper.GetTypeFromSimplifiedName("Non.Existent.Generic<System.Int32>"));
        }

        [Fact]
        public void GetTypeFromSimplifiedName_ShouldReturnNullForViolatedGenericConstraint()
        {
            TypeNameHelper typeNameHelper = new TypeNameHelper();

            // Before the fix, MakeGenericType threw an ArgumentException (Nullable<T> requires a value type).
            Assert.Null(typeNameHelper.GetTypeFromSimplifiedName("System.Nullable<System.String>"));
            Assert.Equal(typeof(int?), typeNameHelper.GetTypeFromSimplifiedName("System.Nullable<System.Int32>"));
        }

        [Theory]
        [InlineData("System.Int32", "[]", "")]
        [InlineData("System.Int32", "*", "")]
        [InlineData("System.Collections.Generic.List", "<System.Collections.Generic.List", "<System.Int32>")]
        public void GetTypeFromSimplifiedName_ShouldNotResolveExcessivelyNestedNames(string start, string repeated, string end)
        {
            TypeNameHelper typeNameHelper = new TypeNameHelper();

            // Before the fix, the recursion ended the process with a stack overflow.
            const int depth = 100_000;
            string name = start + string.Concat(System.Linq.Enumerable.Repeat(repeated, depth)) + end;
            if (repeated.StartsWith("<")) name += new string('>', depth);
            Assert.Null(typeNameHelper.GetTypeFromSimplifiedName(name));
            Assert.Null(typeNameHelper.GetTypeFromSimplifiedName(new string('A', 1_000_000)));
        }

        [Fact]
        public void GetTypeFromSimplifiedName_ShouldResolveNestedNamesUpToTheLimit()
        {
            TypeNameHelper typeNameHelper = new TypeNameHelper();

            Type type = typeof(int);
            for (int i = 0; i < 100; i++) type = type.MakeArrayType();
            string name = typeNameHelper.GetSimplifiedTypeName(type);
            Assert.Equal(type, typeNameHelper.GetTypeFromSimplifiedName(name));
            Assert.Equal(type, typeNameHelper.GetTypeFromSimplifiedName(name));
            Assert.Null(typeNameHelper.GetTypeFromSimplifiedName(name + "[]"));
        }

        [Fact]
        public void MethodsShouldBeThreadSafe()
        {
            TypeNameHelper typeNameHelper = new TypeNameHelper();

            var types = new List<Type>
            {
                typeof(int), typeof(string), typeof(List<double>), typeof(Dictionary<string, TypeNameHelperTests>)
            };

            var tasks = new List<System.Threading.Tasks.Task>();

            for (int i = 0; i < 100; i++)
            {
                tasks.Add(System.Threading.Tasks.Task.Run(() =>
                {
                    foreach (var type in types)
                    {
                        string name = typeNameHelper.GetSimplifiedTypeName(type);
                        Type resolvedType = typeNameHelper.GetTypeFromSimplifiedName(name);
                        Assert.Equal(type, resolvedType);
                    }
                }));
            }

            System.Threading.Tasks.Task.WaitAll(tasks.ToArray());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AllNameFormats_RoundTrip(bool threadSafe)
        {
            var typeNameHelper = new TypeNameHelper(threadSafe);
            var types = new[] { typeof(int), typeof(List<string>[]), typeof(int[,]), typeof(int[][]), typeof(Dictionary<string, TypeNameHelperTests>) };

            foreach (var type in types)
            {
                string simplified = typeNameHelper.GetSimplifiedTypeName(type);
                Assert.Same(simplified, typeNameHelper.GetSimplifiedTypeName(type));
                Assert.Equal(type, typeNameHelper.GetTypeFromSimplifiedName(simplified));
                Assert.Equal(type, typeNameHelper.GetTypeFromSimplifiedName(simplified));

                Assert.Equal(type.FullName, typeNameHelper.GetFullTypeName(type));

                // The short assembly qualified name must still be resolvable by the runtime.
                string assemblyQualified = typeNameHelper.GetAssemblyQualifiedTypeName(type);
                Assert.Same(assemblyQualified, typeNameHelper.GetAssemblyQualifiedTypeName(type));
                Assert.Equal(type, Type.GetType(assemblyQualified));
            }

            string coreLib = typeof(int).Assembly.GetName().Name;
            Assert.Equal("System.Int32[,], " + coreLib, typeNameHelper.GetAssemblyQualifiedTypeName(typeof(int[,])));
            Assert.Null(typeNameHelper.GetFullTypeName(null));
            Assert.Null(typeNameHelper.GetAssemblyQualifiedTypeName(null));
        }

        [Fact]
        public void GetTypeFromSimplifiedName_WithUnloadableSupplementaryAssembly_LogsErrorAndReturnsNull()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var typeNameHelper = new TypeNameHelper();
            typeNameHelper.SupplementaryAssemblies.Add(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "FeatureLoom.DoesNotExist.dll"));

            Assert.Null(typeNameHelper.GetTypeFromSimplifiedName("Some.Unknown.Type"));
            Assert.True(TestHelper.HasAnyLogError());
        }
    }
}