using FeatureLoom.Helpers;
using System;
using Xunit;

namespace FeatureLoom.Extensions;

public class ObjectHandleTests
{
    private sealed class Dummy { }

    [Fact]
    public void Invalid_HasIdZero()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(0, ObjectHandle.Invalid.id);
        Assert.True(ObjectHandle.Invalid.IsInvalid);
        Assert.False(ObjectHandle.Invalid.IsValid);
        Assert.Equal(ObjectHandle.Invalid, default(ObjectHandle));
    }

    [Fact]
    public void Constructor_ImplicitConversion_ToString()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var handle = new ObjectHandle(42);
        Assert.Equal(42, handle.id);
        Assert.True(handle.IsValid);
        Assert.False(handle.IsInvalid);
        Assert.Equal("42", handle.ToString());

        ObjectHandle converted = 42L;
        Assert.Equal(handle, converted);
    }

    [Fact]
    public void Equality_IsBasedOnId()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var a = new ObjectHandle(1);
        var b = new ObjectHandle(1);
        var c = new ObjectHandle(2);

        Assert.True(a.Equals(b));
        Assert.True(a.Equals((object)b));
        Assert.False(a.Equals(c));
        Assert.False(a.Equals((object)1L));
        Assert.False(a.Equals(null));
        Assert.True(a == b);
        Assert.False(a == c);
        Assert.True(a != c);
        Assert.False(a != b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact]
    public void TryGetObject_GetObject_ResolveLiveObjects()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj = new Dummy();
        ObjectHandle handle = obj.GetHandle();

        Assert.True(handle.TryGetObject(out Dummy found));
        Assert.Same(obj, found);
        Assert.Same(obj, handle.GetObject<Dummy>());
        Assert.Same(obj, handle.GetObject<object>());

        Assert.False(handle.TryGetObject(out string wrongType));
        Assert.Null(wrongType);
        Assert.Null(handle.GetObject<string>());

        Assert.False(ObjectHandle.Invalid.TryGetObject(out object _));
        Assert.Null(ObjectHandle.Invalid.GetObject<object>());
    }

    [Fact]
    public void TrySetMetaData_TryGetMetaData_UseReferencedObject()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj = new Dummy();
        ObjectHandle handle = obj.GetHandle();

        Assert.True(handle.TrySetMetaData("key", 5));
        Assert.True(obj.TryGetMetaData("key", out int value));
        Assert.Equal(5, value);
        Assert.True(handle.TryGetMetaData("key", out value));
        Assert.Equal(5, value);
        Assert.False(handle.TryGetMetaData("key", out string _));
        Assert.False(handle.TryGetMetaData("missing", out int _));

        Assert.False(ObjectHandle.Invalid.TrySetMetaData("key", 1));
        Assert.False(ObjectHandle.Invalid.TryGetMetaData("key", out int invalidValue));
        Assert.Equal(0, invalidValue);
    }

    [Fact]
    public void ObjExists_ReflectsRegistration()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj = new Dummy();
        Assert.True(obj.GetHandle().ObjExists());
        Assert.False(ObjectHandle.Invalid.ObjExists());
        Assert.False(new ObjectHandle(long.MaxValue).ObjExists());
    }
}
