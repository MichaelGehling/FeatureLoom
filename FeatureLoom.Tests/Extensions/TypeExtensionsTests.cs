using FeatureLoom.Helpers;
using System;
using System.Collections;
using System.Collections.Generic;
using Xunit;

namespace FeatureLoom.Extensions;

public class TypeExtensionsTests
{
    private interface ITriple<A, B, C> { }
    private sealed class Triple : ITriple<int, string, double> { }
    private class IntList : List<int> { }
    private sealed class DerivedIntList : IntList { }
    private sealed class MultiEnumerable : IEnumerable<int>, IEnumerable<string>
    {
        IEnumerator<int> IEnumerable<int>.GetEnumerator() => throw new NotSupportedException();
        IEnumerator<string> IEnumerable<string>.GetEnumerator() => throw new NotSupportedException();
        IEnumerator IEnumerable.GetEnumerator() => throw new NotSupportedException();
    }

    [Fact]
    public void GetSimplifiedTypeName_DelegatesToTypeNameHelper()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(int)), typeof(int).GetSimplifiedTypeName());
        Assert.Equal(TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(Dictionary<string, List<int>>)), typeof(Dictionary<string, List<int>>).GetSimplifiedTypeName());
    }

    [Theory]
    [InlineData(typeof(int), false)]
    [InlineData(typeof(DateTime), false)]
    [InlineData(typeof(int?), true)]
    [InlineData(typeof(string), true)]
    [InlineData(typeof(object), true)]
    [InlineData(typeof(IList), true)]
    public void IsNullable_DetectsTypesThatAcceptNull(Type type, bool expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(expected, type.IsNullable());
    }

    [Fact]
    public void CanBeGenericArgument_RejectsInvalidTypeArguments()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(typeof(int).CanBeGenericArgument());
        Assert.True(typeof(string).CanBeGenericArgument());
        Assert.True(typeof(List<int>).CanBeGenericArgument());

        Assert.False(((Type)null).CanBeGenericArgument());
        Assert.False(typeof(void).CanBeGenericArgument());
        Assert.False(typeof(int).MakePointerType().CanBeGenericArgument());
        Assert.False(typeof(int).MakeByRefType().CanBeGenericArgument());
        Assert.False(typeof(List<>).CanBeGenericArgument());
        Assert.False(typeof(List<>).GetGenericArguments()[0].CanBeGenericArgument());
        Assert.False(typeof(Span<int>).CanBeGenericArgument());
        Assert.False(typeof(ReadOnlySpan<char>).CanBeGenericArgument());
    }

    [Fact]
    public void CanBeGenericArgument_RejectsRuntimeByRefLikeTypes()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // These are byref-like on every runtime, but .NET Framework does not mark them with IsByRefLikeAttribute.
        Assert.False(typeof(TypedReference).CanBeGenericArgument());
        Assert.False(typeof(RuntimeArgumentHandle).CanBeGenericArgument());
        Assert.False(typeof(ArgIterator).CanBeGenericArgument());
    }

    [Fact]
    public void ImplementsGenericInterface_ChecksSelfAndInterfaces()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(typeof(List<int>).ImplementsGenericInterface(typeof(IEnumerable<>)));
        Assert.True(typeof(IEnumerable<int>).ImplementsGenericInterface(typeof(IEnumerable<>)));
        Assert.True(typeof(string).ImplementsGenericInterface(typeof(IEnumerable<>)));
        Assert.True(typeof(DerivedIntList).ImplementsGenericInterface(typeof(IList<>)));
        Assert.False(typeof(List<int>).ImplementsGenericInterface(typeof(IDictionary<,>)));
        Assert.False(typeof(int).ImplementsGenericInterface(typeof(IEnumerable<>)));
    }

    [Fact]
    public void ImplementsInterface_ChecksSelfAndClosedInterfaces()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(typeof(List<int>).ImplementsInterface(typeof(IList)));
        Assert.True(typeof(IList).ImplementsInterface(typeof(IList)));
        Assert.True(typeof(List<int>).ImplementsInterface(typeof(IEnumerable<int>)));
        Assert.False(typeof(List<int>).ImplementsInterface(typeof(IEnumerable<string>)));
        Assert.False(typeof(List<int>).ImplementsInterface(typeof(IEnumerable<>)));
        Assert.False(typeof(int).ImplementsInterface(typeof(IList)));
    }

    [Fact]
    public void GetFirstTypeParamOfGenericInterface_ReturnsFirstArgumentOrNull()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(typeof(string), typeof(Dictionary<string, int>).GetFirstTypeParamOfGenericInterface(typeof(IDictionary<,>)));
        Assert.Equal(typeof(int), typeof(DerivedIntList).GetFirstTypeParamOfGenericInterface(typeof(IEnumerable<>)));
        Assert.Equal(typeof(string), typeof(IEnumerable<string>).GetFirstTypeParamOfGenericInterface(typeof(IEnumerable<>)));
        Assert.Null(typeof(int).GetFirstTypeParamOfGenericInterface(typeof(IEnumerable<>)));
    }

    [Fact]
    public void GetAllTypeParamsOfGenericInterface_ReturnsAllArgumentsOrNull()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(new[] { typeof(string), typeof(int) }, typeof(Dictionary<string, int>).GetAllTypeParamsOfGenericInterface(typeof(IDictionary<,>)));
        Assert.Equal(new[] { typeof(int), typeof(string), typeof(double) }, typeof(Triple).GetAllTypeParamsOfGenericInterface(typeof(ITriple<,,>)));
        Assert.Equal(new[] { typeof(long) }, typeof(IList<long>).GetAllTypeParamsOfGenericInterface(typeof(IList<>)));
        Assert.Null(typeof(List<int>).GetAllTypeParamsOfGenericInterface(typeof(IDictionary<,>)));
    }

    [Fact]
    public void GetTypeParams_WithMultipleImplementations_ReturnsAnImplementedOne()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Type param = typeof(MultiEnumerable).GetFirstTypeParamOfGenericInterface(typeof(IEnumerable<>));
        Assert.True(param == typeof(int) || param == typeof(string));
    }

    [Fact]
    public void TryGetTypeParamsOfGenericInterface_OneParam()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(typeof(List<int>).TryGetTypeParamsOfGenericInterface(typeof(IEnumerable<>), out Type p1));
        Assert.Equal(typeof(int), p1);

        Assert.True(typeof(IEnumerable<string>).TryGetTypeParamsOfGenericInterface(typeof(IEnumerable<>), out p1));
        Assert.Equal(typeof(string), p1);

        // Fewer out parameters than type arguments: the leading arguments are returned.
        Assert.True(typeof(Dictionary<string, int>).TryGetTypeParamsOfGenericInterface(typeof(IDictionary<,>), out p1));
        Assert.Equal(typeof(string), p1);

        Assert.False(typeof(int).TryGetTypeParamsOfGenericInterface(typeof(IEnumerable<>), out p1));
        Assert.Null(p1);
    }

    [Fact]
    public void TryGetTypeParamsOfGenericInterface_TwoParams()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(typeof(Dictionary<string, int>).TryGetTypeParamsOfGenericInterface(typeof(IDictionary<,>), out Type p1, out Type p2));
        Assert.Equal(typeof(string), p1);
        Assert.Equal(typeof(int), p2);

        Assert.True(typeof(IDictionary<int, bool>).TryGetTypeParamsOfGenericInterface(typeof(IDictionary<,>), out p1, out p2));
        Assert.Equal(typeof(int), p1);
        Assert.Equal(typeof(bool), p2);

        // More out parameters than type arguments fails.
        Assert.False(typeof(List<int>).TryGetTypeParamsOfGenericInterface(typeof(IEnumerable<>), out p1, out p2));

        Assert.False(typeof(List<int>).TryGetTypeParamsOfGenericInterface(typeof(IDictionary<,>), out p1, out p2));
        Assert.Null(p1);
        Assert.Null(p2);
    }

    [Fact]
    public void TryGetTypeParamsOfGenericInterface_ThreeParams()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(typeof(Triple).TryGetTypeParamsOfGenericInterface(typeof(ITriple<,,>), out Type p1, out Type p2, out Type p3));
        Assert.Equal(typeof(int), p1);
        Assert.Equal(typeof(string), p2);
        Assert.Equal(typeof(double), p3);

        Assert.True(typeof(ITriple<byte, char, bool>).TryGetTypeParamsOfGenericInterface(typeof(ITriple<,,>), out p1, out p2, out p3));
        Assert.Equal(typeof(byte), p1);
        Assert.Equal(typeof(char), p2);
        Assert.Equal(typeof(bool), p3);

        Assert.False(typeof(Dictionary<string, int>).TryGetTypeParamsOfGenericInterface(typeof(IDictionary<,>), out p1, out p2, out p3));

        Assert.False(typeof(int).TryGetTypeParamsOfGenericInterface(typeof(ITriple<,,>), out p1, out p2, out p3));
        Assert.Null(p1);
        Assert.Null(p2);
        Assert.Null(p3);
    }

    [Fact]
    public void IsOfGenericType_FindsClassesInBaseChain()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(typeof(List<int>).IsOfGenericType(typeof(List<>), out Type concrete));
        Assert.Equal(typeof(List<int>), concrete);

        Assert.True(typeof(DerivedIntList).IsOfGenericType(typeof(List<>), out concrete));
        Assert.Equal(typeof(List<int>), concrete);

        Assert.True(typeof(List<>).IsOfGenericType(typeof(List<>), out concrete));
        Assert.Equal(typeof(List<>), concrete);

        Assert.True(typeof(DerivedIntList).IsOfGenericType(typeof(List<>)));
        Assert.False(typeof(string).IsOfGenericType(typeof(List<>)));
        Assert.False(typeof(object).IsOfGenericType(typeof(List<>)));
    }

    [Fact]
    public void IsOfGenericType_FindsInterfaces()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(typeof(DerivedIntList).IsOfGenericType(typeof(IEnumerable<>), out Type concrete));
        Assert.Equal(typeof(IEnumerable<int>), concrete);

        Assert.True(typeof(IList<string>).IsOfGenericType(typeof(IEnumerable<>), out concrete));
        Assert.Equal(typeof(IEnumerable<string>), concrete);

        Assert.False(typeof(int).IsOfGenericType(typeof(IEnumerable<>), out concrete));
        Assert.Null(concrete);
    }

    [Fact]
    public void IsOfGenericType_InvalidArguments()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.False(((Type)null).IsOfGenericType(typeof(List<>), out Type concrete));
        Assert.Null(concrete);
        Assert.Throws<ArgumentNullException>(() => typeof(int).IsOfGenericType(null));
        Assert.Throws<ArgumentException>(() => typeof(List<int>).IsOfGenericType(typeof(List<int>)));
    }

    [Fact]
    public void IsAssignableTo_IsInverseOfIsAssignableFrom()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Called explicitly, because modern runtimes provide an instance method with the same name.
        Assert.True(TypeExtensions.IsAssignableTo(typeof(string), typeof(object)));
        Assert.True(TypeExtensions.IsAssignableTo(typeof(List<int>), typeof(IEnumerable<int>)));
        Assert.True(TypeExtensions.IsAssignableTo(typeof(int), typeof(int?)));
        Assert.False(TypeExtensions.IsAssignableTo(typeof(object), typeof(string)));
        Assert.False(TypeExtensions.IsAssignableTo(typeof(int), typeof(long)));
    }

    public enum TestEnum : ushort { A, B }

    [Theory]
    [InlineData(typeof(byte), true, true, false, true, false)]
    [InlineData(typeof(sbyte), true, true, true, false, false)]
    [InlineData(typeof(short), true, true, true, false, false)]
    [InlineData(typeof(ushort), true, true, false, true, false)]
    [InlineData(typeof(int), true, true, true, false, false)]
    [InlineData(typeof(uint), true, true, false, true, false)]
    [InlineData(typeof(long), true, true, true, false, false)]
    [InlineData(typeof(ulong), true, true, false, true, false)]
    [InlineData(typeof(float), true, false, false, false, true)]
    [InlineData(typeof(double), true, false, false, false, true)]
    [InlineData(typeof(decimal), true, false, false, false, true)]
    [InlineData(typeof(char), false, false, false, false, false)]
    [InlineData(typeof(bool), false, false, false, false, false)]
    [InlineData(typeof(string), false, false, false, false, false)]
    [InlineData(typeof(object), false, false, false, false, false)]
    [InlineData(typeof(int?), false, false, false, false, false)]
    [InlineData(typeof(TestEnum), true, true, false, true, false)] // enums are classified by their underlying type
    public void NumericTypeChecks(Type type, bool numeric, bool integer, bool signedInteger, bool unsignedInteger, bool floatingOrDecimal)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(numeric, type.IsNumericType());
        Assert.Equal(integer, type.IsIntegerType());
        Assert.Equal(signedInteger, type.IsSignedIntegerType());
        Assert.Equal(unsignedInteger, type.IsUnsignedIntegerType());
        Assert.Equal(floatingOrDecimal, type.IsDecimalType());
    }

    [Fact]
    public void GetTypeFromTypeCode_MapsAllDefinedCodes()
    {
        using var testContext = TestHelper.PrepareTestContext();

        foreach (TypeCode code in Enum.GetValues(typeof(TypeCode)))
        {
            Type type = code.GetTypeFromTypeCode();
            if (code == TypeCode.Empty) Assert.Null(type);
            else Assert.Equal(code, Type.GetTypeCode(type));
        }

        Assert.Null(((TypeCode)17).GetTypeFromTypeCode());
        Assert.Null(((TypeCode)19).GetTypeFromTypeCode());
        Assert.Null(((TypeCode)(-1)).GetTypeFromTypeCode());
    }
}
