using System;
using System.Threading;

namespace FeatureLoom.Helpers;

/// <summary>
/// Provides a zero-allocation, optionally thread-safe lazy initializer for reference types using a custom factory delegate.
/// <para>
/// <b>Features:</b>
/// <list type="bullet">
/// <item>Supports custom factory delegate for value creation.</item>
/// <item>Thread-safe initialization using <see cref="Interlocked.CompareExchange(ref object, object, object)"/> when <c>threadSafe</c> is <c>true</c> (default).</item>
/// <item>Optionally disables thread safety for maximum performance when <c>threadSafe</c> is <c>false</c> (only safe for single-threaded use).</item>
/// <item>Optionally clears the factory after first use to minimize memory usage.</item>
/// <item>Allows resetting the value via <see cref="RemoveObj"/>; re-initialization depends on <c>clearFactoryAfterConstruction</c>.</item>
/// </list>
/// </para>
/// <para>
/// <b>Behavior of <c>clearFactoryAfterConstruction</c>:</b>
/// <list type="bullet">
/// <item>If <c>true</c> (default): The factory is cleared after the first initialization. <see cref="RemoveObj"/> will make further initialization impossible, and accessing <see cref="Obj"/> will throw an <see cref="InvalidOperationException"/>.</item>
/// <item>If <c>false</c>: The factory is retained, allowing <see cref="RemoveObj"/> to reset and re-initialize the value multiple times.</item>
/// </list>
/// </para>
/// <para>
/// <b>Thread Safety:</b> If <c>threadSafe</c> is <c>true</c> (default), initialization is safe for concurrent access. If <c>false</c>, no synchronization is performed and the struct is only safe for single-threaded use.
/// </para>
/// </summary>
/// <typeparam name="T">Reference type to be lazily initialized.</typeparam>
public struct LazyFactoryValue<T> where T : class
{
    private T obj;
    private Func<T> factory;
    private bool threadSafe;
    private bool clearFactoryAfterConstruction;

    /// <summary>
    /// Initializes the lazy value with a custom factory.
    /// </summary>
    /// <param name="factory">The factory delegate used to create the value.</param>
    /// <param name="threadSafe">
    /// If <c>true</c> (default), initialization is thread-safe and safe for concurrent access.
    /// If <c>false</c>, no synchronization is performed and the struct is only safe for single-threaded use.
    /// </param>
    /// <param name="clearFactoryAfterConstruction">
    /// If <c>true</c> (default), the factory is cleared after first use and the value cannot be re-initialized after <see cref="RemoveObj"/>.
    /// If <c>false</c>, the factory is retained and the value can be re-initialized after <see cref="RemoveObj"/>.
    /// </param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="factory"/> is null.</exception>
    public LazyFactoryValue(Func<T> factory, bool threadSafe = true, bool clearFactoryAfterConstruction = true)
    {
        this.obj = null;
        this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
        this.threadSafe = threadSafe;
        this.clearFactoryAfterConstruction = clearFactoryAfterConstruction;
    }

    /// <summary>
    /// Gets the lazily initialized value, creating it if necessary using the provided factory.
    /// Throws <see cref="InvalidOperationException"/> if the factory was cleared and the value does not exist.
    /// Setting the value replaces an existing value and always clears the factory, so a later <see cref="RemoveObj"/> cannot re-initialize it.
    /// </summary>
    public T Obj
    {
        get => obj ?? Create();
        set
        {
            obj = value;
            factory = null;
        }
    }

    private T Create()
    {
        var currentFactory = factory;
        if (currentFactory == null)
        {
            // A concurrent initialization may have stored the value and cleared the factory after obj was checked.
            var existing = Volatile.Read(ref obj);
            if (existing != null) return existing;
            throw new InvalidOperationException("Factory was already cleared.");
        }

        var value = currentFactory();
        if (threadSafe) value = Interlocked.CompareExchange(ref obj, value, null) ?? value;
        else obj = value;
        // Cleared only after obj was stored, so a reader that finds no factory also finds the value.
        if (clearFactoryAfterConstruction) factory = null;
        return value;
    }

    /// <summary>
    /// Gets the value if it exists, or <c>null</c> if it has not been created.
    /// </summary>
    public T ObjIfExists => obj;

    /// <summary>
    /// Indicates whether the value has been created.
    /// </summary>
    public bool Exists => obj != null;

    /// <summary>Gets or sets whether initialization and <see cref="SetObj"/> are synchronized for concurrent access.</summary>
    public bool ThreadSafe { get => threadSafe; set => threadSafe = value; }
    /// <summary>Gets or sets whether the factory is cleared after the value was created or set via <see cref="SetObj"/>.</summary>
    public bool ClearFactoryAfterConstruction { get => clearFactoryAfterConstruction; set => clearFactoryAfterConstruction = value; }

    /// <summary>
    /// Removes the current value. If <c>clearFactoryAfterConstruction</c> is <c>true</c>, the factory is also cleared and the value cannot be re-initialized.
    /// </summary>
    public void RemoveObj()
    {
        obj = null;
        if (clearFactoryAfterConstruction) factory = null;
    }

    /// <summary>
    /// Sets the value only if it was not created yet, as if the factory had produced it; an existing value is kept.
    /// If <c>clearFactoryAfterConstruction</c> is <c>true</c>, the factory is cleared.
    /// </summary>
    /// <param name="value">The value to use if none exists yet.</param>
    public void SetObj(T value)
    {
        if (threadSafe) Interlocked.CompareExchange(ref obj, value, null);
        else if (obj == null) obj = value;
        if (clearFactoryAfterConstruction) factory = null;
    }

    /// <summary>
    /// Implicitly converts the <see cref="LazyFactoryValue{T}"/> to its underlying value.
    /// </summary>
    /// <remarks>
    /// <b>Struct-copy pitfall:</b> The conversion receives a copy of the struct. If the value was not created yet,
    /// the factory runs on that copy and the created value is <b>not</b> stored in the original instance, so every
    /// conversion before the first <see cref="Obj"/> access creates a new value.
    /// Access <see cref="Obj"/> on the field instead when lazy creation is expected.
    /// </remarks>
    public static implicit operator T(LazyFactoryValue<T> lazy) => lazy.Obj;
}