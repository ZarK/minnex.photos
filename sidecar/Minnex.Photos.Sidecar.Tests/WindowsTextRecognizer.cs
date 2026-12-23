using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Minnex.Photos.Sidecar;

/// <summary>
/// Windows' own OCR engine (<c>Windows.Media.Ocr</c>), an independent reference for the text reader
/// on Windows: called in process through its WinRT ABI, activation factories from combase and
/// interface methods by their vtable slots, with the OCR languages of the user's profile.
/// <para>
/// One instance owns one engine and is used by one thread at a time. Methods block until the
/// engine's asynchronous operation completes.
/// </para>
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsTextRecognizer : IDisposable
{
  public const string EngineName = "Windows.Media.Ocr";

  private const int BgraPixelFormat = 87;
  private const int BytesPerPixel = 4;
  private const int WriteAccess = 2;
  private const int AsyncCompleted = 1;

  private static readonly Guid OcrEngineStaticsIid = new("5bffa85a-3384-3540-9940-699120d428a8");
  private static readonly Guid SoftwareBitmapFactoryIid = new("c99feb69-2d62-4d47-a6b3-4fdb6a07fdf8");
  private static readonly Guid MemoryBufferIid = new("fbc4dd2a-245b-11e4-af98-689423260cf8");
  private static readonly Guid MemoryBufferByteAccessIid = new("5b0d3235-4dba-4d44-865e-8f1d0e4fd04d");
  private static readonly Guid ClosableIid = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");
  private static readonly Guid AsyncInfoIid = new("00000036-0000-0000-c000-000000000046");
  private static readonly Guid OcrResultIid = new("9bd235b2-175b-3d6a-92e2-388c206e2f63");
  private static readonly Guid AsyncOperationCompletedHandlerPiid = new("fcdcf02c-e5d8-4478-915a-4d90b74b83a5");

  /// <summary>The IID of <c>AsyncOperationCompletedHandler&lt;OcrResult&gt;</c>, the callback the engine completes into.</summary>
  internal static readonly Guid OcrResultCompletedHandlerIid = ParameterizedIid(
          $"pinterface({{{AsyncOperationCompletedHandlerPiid}}};rc(Windows.Media.Ocr.OcrResult;{{{OcrResultIid}}}))");

  private static readonly object FactoryGate = new();
  private static IntPtr engineStatics;
  private static IntPtr bitmapFactory;

  private IntPtr engine;

  private WindowsTextRecognizer(IntPtr engine, string languageTag, int maxImageDimension)
  {
    this.engine = engine;
    LanguageTag = languageTag;
    MaxImageDimension = maxImageDimension;
  }

  public string Engine => EngineName;

  /// <summary>The Windows build the engine ships with.</summary>
  public string EngineVersion => Environment.OSVersion.Version.ToString();

  /// <summary>The BCP-47 tag of the language the engine reads, for example <c>nb</c> or <c>en-US</c>.</summary>
  public string LanguageTag { get; }

  /// <summary>The largest width or height the engine accepts.</summary>
  public int MaxImageDimension { get; }

  /// <summary>
  /// Creates an engine for the user's profile languages. Null when no OCR language of the profile
  /// is installed; the caller reports the reader as blocked.
  /// </summary>
  public static WindowsTextRecognizer? TryCreate()
  {
    EnsureFactories();
    IntPtr created;
    // IOcrEngineStatics.TryCreateFromUserProfileLanguages
    Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(engineStatics, 10))(engineStatics, &created));
    if (created == IntPtr.Zero)
    {
      return null;
    }

    try
    {
      uint maxDimension;
      // IOcrEngineStatics.get_MaxImageDimension
      Check(((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(engineStatics, 6))(engineStatics, &maxDimension));
      IntPtr language;
      // IOcrEngine.get_RecognizerLanguage, then ILanguage.get_LanguageTag
      Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(created, 7))(created, &language));
      string tag;
      try
      {
        IntPtr hstring;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(language, 6))(language, &hstring));
        tag = TakeString(hstring);
      }
      finally
      {
        Release(language);
      }

      return new WindowsTextRecognizer(created, tag, checked((int)maxDimension));
    }
    catch
    {
      Release(created);
      throw;
    }
  }

  /// <summary>Reads the text of an opaque 8-bit picture in blue, green, red order.</summary>
  public TextRecognition Recognize(BgrPixels picture)
  {
    ArgumentNullException.ThrowIfNull(picture);
    var bgra = new byte[checked(picture.Width * picture.Height * BytesPerPixel)];
    for (var pixel = 0; pixel < picture.Width * picture.Height; pixel++)
    {
      bgra[(pixel * 4) + 0] = picture.Data[(pixel * 3) + 0];
      bgra[(pixel * 4) + 1] = picture.Data[(pixel * 3) + 1];
      bgra[(pixel * 4) + 2] = picture.Data[(pixel * 3) + 2];
      bgra[(pixel * 4) + 3] = 255;
    }

    return Recognize(bgra, picture.Width, picture.Height);
  }

  /// <summary>
  /// Reads the text of an opaque 8-bit BGRA image, <paramref name="width"/> by <paramref name="height"/>
  /// pixels in rows of 4 x <paramref name="width"/> bytes. Returns the engine's lines in reading order
  /// and the angle of the text in degrees, when the engine measured one. The engine reads colour
  /// pixels as the platform's own decoders give them; a grayscale copy found fewer words.
  /// </summary>
  public TextRecognition Recognize(ReadOnlySpan<byte> bgra, int width, int height)
  {
    ObjectDisposedException.ThrowIf(engine == IntPtr.Zero, this);
    if (width <= 0 || height <= 0 || bgra.Length != checked(width * height * BytesPerPixel))
    {
      throw new ArgumentException("The pixel buffer must hold exactly width x height BGRA pixels.", nameof(bgra));
    }

    if (width > MaxImageDimension || height > MaxImageDimension)
    {
      throw new ArgumentException($"The OCR engine reads images of at most {MaxImageDimension} pixels on each side.", nameof(bgra));
    }

    var bitmap = CreateBitmap(bgra, width, height);
    try
    {
      IntPtr operation;
      // IOcrEngine.RecognizeAsync
      Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(engine, 6))(engine, bitmap, &operation));
      try
      {
        AwaitOperation(operation);
        IntPtr result;
        // IAsyncOperation<OcrResult>.GetResults
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(operation, 8))(operation, &result));
        try
        {
          return ReadResult(result);
        }
        finally
        {
          Release(result);
        }
      }
      finally
      {
        CloseAndRelease(operation, AsyncInfoIid);
      }
    }
    finally
    {
      CloseAndRelease(bitmap, ClosableIid);
    }
  }

  public void Dispose()
  {
    var owned = engine;
    engine = IntPtr.Zero;
    Release(owned);
  }

  /// <summary>
  /// The IID Windows derives for an instance of a parameterized interface: a name-based (SHA-1) UUID
  /// of the instance's type signature in the WinRT namespace.
  /// </summary>
  internal static Guid ParameterizedIid(string signature)
  {
    ReadOnlySpan<byte> winRtNamespace =
    [
      0x11, 0xf4, 0x7a, 0xd5, 0x7b, 0x73, 0x42, 0xc0, 0xab, 0xae, 0x87, 0x8b, 0x1e, 0x16, 0xad, 0xee,
    ];
    var name = Encoding.UTF8.GetBytes(signature);
    var input = new byte[winRtNamespace.Length + name.Length];
    winRtNamespace.CopyTo(input);
    name.CopyTo(input, winRtNamespace.Length);
    var hash = SHA1.HashData(input);
    hash[6] = (byte)((hash[6] & 0x0f) | 0x50);
    hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
    return new Guid(hash.AsSpan(0, 16), bigEndian: true);
  }

  private static TextRecognition ReadResult(IntPtr result)
  {
    IntPtr lines;
    // IOcrResult.get_Lines
    Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(result, 6))(result, &lines));
    var texts = new List<string>();
    try
    {
      uint count;
      // IVectorView<OcrLine>.get_Size
      Check(((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(lines, 7))(lines, &count));
      for (uint index = 0; index < count; index++)
      {
        IntPtr line;
        // IVectorView<OcrLine>.GetAt
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(lines, 6))(lines, index, &line));
        try
        {
          IntPtr hstring;
          // IOcrLine.get_Text
          Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(line, 7))(line, &hstring));
          texts.Add(TakeString(hstring));
        }
        finally
        {
          Release(line);
        }
      }
    }
    finally
    {
      Release(lines);
    }

    IntPtr angleReference;
    // IOcrResult.get_TextAngle: an IReference<double>, null when the engine measured no angle.
    Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(result, 7))(result, &angleReference));
    double? angle = null;
    if (angleReference != IntPtr.Zero)
    {
      try
      {
        double value;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, double*, int>)Slot(angleReference, 6))(angleReference, &value));
        angle = value;
      }
      finally
      {
        Release(angleReference);
      }
    }

    return new TextRecognition(texts, angle);
  }

  private static IntPtr CreateBitmap(ReadOnlySpan<byte> bgra, int width, int height)
  {
    IntPtr bitmap;
    // ISoftwareBitmapFactory.Create
    Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int, int, IntPtr*, int>)Slot(bitmapFactory, 6))(bitmapFactory, BgraPixelFormat, width, height, &bitmap));
    try
    {
      IntPtr buffer;
      // ISoftwareBitmap.LockBuffer
      Check(((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)Slot(bitmap, 15))(bitmap, WriteAccess, &buffer));
      try
      {
        BitmapPlaneDescription plane;
        // IBitmapBuffer.GetPlaneDescription
        Check(((delegate* unmanaged[Stdcall]<IntPtr, int, BitmapPlaneDescription*, int>)Slot(buffer, 7))(buffer, 0, &plane));
        var memoryBuffer = QueryInterface(buffer, MemoryBufferIid);
        try
        {
          IntPtr reference;
          // IMemoryBuffer.CreateReference
          Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(memoryBuffer, 6))(memoryBuffer, &reference));
          try
          {
            var byteAccess = QueryInterface(reference, MemoryBufferByteAccessIid);
            try
            {
              byte* data;
              uint capacity;
              // IMemoryBufferByteAccess.GetBuffer
              Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, int>)Slot(byteAccess, 3))(byteAccess, &data, &capacity));
              var rowBytes = width * BytesPerPixel;
              if (plane.Width != width || plane.Height != height || plane.Stride < rowBytes
                      || (long)plane.StartIndex + (long)plane.Stride * (height - 1) + rowBytes > capacity)
              {
                throw new InvalidOperationException("The OCR bitmap buffer does not match the image size.");
              }

              for (var row = 0; row < height; row++)
              {
                bgra.Slice(row * rowBytes, rowBytes).CopyTo(new Span<byte>(data + plane.StartIndex + ((long)row * plane.Stride), rowBytes));
              }
            }
            finally
            {
              Release(byteAccess);
            }
          }
          finally
          {
            CloseAndRelease(reference, ClosableIid);
          }
        }
        finally
        {
          Release(memoryBuffer);
        }
      }
      finally
      {
        CloseAndRelease(buffer, ClosableIid);
      }
    }
    catch
    {
      CloseAndRelease(bitmap, ClosableIid);
      throw;
    }

    return bitmap;
  }

  /// <summary>
  /// Blocks until the operation completes. The completion handler is a small COM object whose Invoke
  /// the engine calls on one of its own threads; it records the status and releases the wait.
  /// </summary>
  private static void AwaitOperation(IntPtr operation)
  {
    using var completion = new OperationCompletion();
    var handler = CompletionHandler.Create(completion);
    try
    {
      // IAsyncOperation<OcrResult>.put_Completed: the operation keeps its own reference.
      Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(operation, 6))(operation, handler));
    }
    finally
    {
      Release(handler);
    }

    completion.Signal.Wait();
    if (completion.Status == AsyncCompleted)
    {
      return;
    }

    var info = QueryInterface(operation, AsyncInfoIid);
    try
    {
      int error;
      // IAsyncInfo.get_ErrorCode
      Check(((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(info, 8))(info, &error));
      Marshal.ThrowExceptionForHR(error < 0 ? error : unchecked((int)0x80004004));
    }
    finally
    {
      Release(info);
    }
  }

  private static void EnsureFactories()
  {
    lock (FactoryGate)
    {
      if (engineStatics != IntPtr.Zero)
      {
        return;
      }

      // Engine threads call back into the process, which needs a multithreaded apartment for as
      // long as it runs; the usage cookie is never released.
      Check(CoIncrementMTAUsage(out _));
      var statics = ActivationFactory("Windows.Media.Ocr.OcrEngine", OcrEngineStaticsIid);
      bitmapFactory = ActivationFactory("Windows.Graphics.Imaging.SoftwareBitmap", SoftwareBitmapFactoryIid);
      engineStatics = statics;
    }
  }

  private static IntPtr ActivationFactory(string runtimeClass, Guid iid)
  {
    IntPtr className;
    Check(WindowsCreateString(runtimeClass, (uint)runtimeClass.Length, out className));
    try
    {
      Check(RoGetActivationFactory(className, in iid, out var factory));
      return factory;
    }
    finally
    {
      WindowsDeleteString(className);
    }
  }

  private static IntPtr Slot(IntPtr instance, int slot) => (*(IntPtr**)instance)[slot];

  private static IntPtr QueryInterface(IntPtr instance, Guid iid)
  {
    Check(Marshal.QueryInterface(instance, in iid, out var result));
    return result;
  }

  private static void Release(IntPtr instance)
  {
    if (instance != IntPtr.Zero)
    {
      Marshal.Release(instance);
    }
  }

  /// <summary>Closes an object through the given close-capable interface (IClosable or IAsyncInfo) and releases it.</summary>
  private static void CloseAndRelease(IntPtr instance, Guid closeIid)
  {
    if (instance == IntPtr.Zero)
    {
      return;
    }

    if (Marshal.QueryInterface(instance, in closeIid, out var closable) >= 0)
    {
      // IClosable.Close is slot 6; IAsyncInfo.Close is slot 10.
      var slot = closeIid == AsyncInfoIid ? 10 : 6;
      ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(closable, slot))(closable);
      Marshal.Release(closable);
    }

    Marshal.Release(instance);
  }

  private static string TakeString(IntPtr hstring)
  {
    if (hstring == IntPtr.Zero)
    {
      return string.Empty;
    }

    try
    {
      var buffer = WindowsGetStringRawBuffer(hstring, out var length);
      return new string(buffer, 0, checked((int)length));
    }
    finally
    {
      WindowsDeleteString(hstring);
    }
  }

  private static void Check(int hresult)
  {
    if (hresult < 0)
    {
      Marshal.ThrowExceptionForHR(hresult);
    }
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct BitmapPlaneDescription
  {
    public int StartIndex;
    public int Width;
    public int Height;
    public int Stride;
  }

  private sealed class OperationCompletion : IDisposable
  {
    public ManualResetEventSlim Signal { get; } = new(false);

    public int Status { get; set; }

    public void Dispose() => Signal.Dispose();
  }

  /// <summary>
  /// The native <c>AsyncOperationCompletedHandler&lt;OcrResult&gt;</c>: a vtable pointer, a reference
  /// count and a handle to the managed completion. It answers IUnknown, IAgileObject (the engine may
  /// call it from any thread) and its own IID.
  /// </summary>
  private static class CompletionHandler
  {
    private static readonly Guid UnknownIid = new("00000000-0000-0000-c000-000000000046");
    private static readonly Guid AgileObjectIid = new("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90");
    private static readonly IntPtr* VTable = CreateVTable();

    public static IntPtr Create(OperationCompletion completion)
    {
      var instance = (HandlerInstance*)NativeMemory.Alloc((nuint)sizeof(HandlerInstance));
      instance->VTable = VTable;
      instance->References = 1;
      instance->Completion = GCHandle.ToIntPtr(GCHandle.Alloc(completion));
      return (IntPtr)instance;
    }

    private static IntPtr* CreateVTable()
    {
      var table = (IntPtr*)NativeMemory.Alloc((nuint)(4 * sizeof(IntPtr)));
      table[0] = (IntPtr)(delegate* unmanaged[Stdcall]<HandlerInstance*, Guid*, IntPtr*, int>)&QueryInterface;
      table[1] = (IntPtr)(delegate* unmanaged[Stdcall]<HandlerInstance*, uint>)&AddRef;
      table[2] = (IntPtr)(delegate* unmanaged[Stdcall]<HandlerInstance*, uint>)&Release;
      table[3] = (IntPtr)(delegate* unmanaged[Stdcall]<HandlerInstance*, IntPtr, int, int>)&Invoke;
      return table;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvStdcall) })]
    private static int QueryInterface(HandlerInstance* instance, Guid* iid, IntPtr* result)
    {
      if (*iid == UnknownIid || *iid == AgileObjectIid || *iid == OcrResultCompletedHandlerIid)
      {
        Interlocked.Increment(ref instance->References);
        *result = (IntPtr)instance;
        return 0;
      }

      *result = IntPtr.Zero;
      return unchecked((int)0x80004002);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvStdcall) })]
    private static uint AddRef(HandlerInstance* instance) => (uint)Interlocked.Increment(ref instance->References);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvStdcall) })]
    private static uint Release(HandlerInstance* instance)
    {
      var remaining = Interlocked.Decrement(ref instance->References);
      if (remaining == 0)
      {
        GCHandle.FromIntPtr(instance->Completion).Free();
        NativeMemory.Free(instance);
      }

      return (uint)remaining;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvStdcall) })]
    private static int Invoke(HandlerInstance* instance, IntPtr operation, int status)
    {
      var completion = (OperationCompletion)GCHandle.FromIntPtr(instance->Completion).Target!;
      completion.Status = status;
      completion.Signal.Set();
      return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandlerInstance
    {
      public IntPtr* VTable;
      public int References;
      public IntPtr Completion;
    }
  }

  [DllImport("combase.dll", ExactSpelling = true)]
  private static extern int RoGetActivationFactory(IntPtr activatableClassId, in Guid iid, out IntPtr factory);

  [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
  private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

  [DllImport("combase.dll", ExactSpelling = true)]
  private static extern int WindowsDeleteString(IntPtr hstring);

  [DllImport("combase.dll", ExactSpelling = true)]
  private static extern char* WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

  [DllImport("ole32.dll", ExactSpelling = true)]
  private static extern int CoIncrementMTAUsage(out IntPtr cookie);
}
