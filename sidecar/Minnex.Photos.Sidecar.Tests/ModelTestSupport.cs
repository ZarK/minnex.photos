using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar;

internal static class ModelTestSupport
{
  public static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  public static TException RequireThrows<TException>(Action action, string message) where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException exception)
    {
      return exception;
    }

    throw new InvalidOperationException(message);
  }

  public static async Task<TException> RequireThrowsAsync<TException>(Func<Task> action, string message) where TException : Exception
  {
    try
    {
      await action();
    }
    catch (TException exception)
    {
      return exception;
    }

    throw new InvalidOperationException(message);
  }

  public static string CreateTempDirectory(string area)
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", area, Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    return root;
  }

  public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

  /// <summary>
  /// A real ONNX model with one Identity node from float input "x" of shape [n, 4] to output "y",
  /// written as its protobuf bytes. ONNX Runtime loads and runs it like any model file.
  /// </summary>
  public static string WriteIdentityModel(string directory, string name = "identity.onnx")
  {
    static byte[] Key(int field, int wireType) => Varint((ulong)((field << 3) | wireType));
    static byte[] Varint(ulong value)
    {
      var bytes = new List<byte>();
      do
      {
        var next = (byte)(value & 0x7F);
        value >>= 7;
        bytes.Add(value == 0 ? next : (byte)(next | 0x80));
      }
      while (value != 0);
      return bytes.ToArray();
    }

    static byte[] Number(int field, long value) => Key(field, 0).Concat(Varint((ulong)value)).ToArray();
    static byte[] Message(int field, params byte[][] parts)
    {
      var payload = parts.SelectMany(part => part).ToArray();
      return Key(field, 2).Concat(Varint((ulong)payload.Length)).Concat(payload).ToArray();
    }

    static byte[] Text(int field, string value) => Message(field, Encoding.UTF8.GetBytes(value));

    // ValueInfoProto { name, type: TypeProto { tensor_type { elem_type FLOAT, shape [n, 4] } } }
    static byte[] Tensor(int field, string valueName) => Message(
        field,
        Text(1, valueName),
        Message(2, Message(1, Number(1, 1), Message(2, Message(1, Text(2, "n")), Message(1, Number(1, 4))))));

    var node = Message(1, Text(1, "x"), Text(2, "y"), Text(4, "Identity"));
    var graph = Message(7, node, Text(2, "identity"), Tensor(11, "x"), Tensor(12, "y"));
    var model = Number(1, 8).Concat(Message(8, Number(2, 13))).Concat(graph).ToArray();
    var path = Path.Combine(directory, name);
    File.WriteAllBytes(path, model);
    return path;
  }

  /// <summary>The configured models root when it holds the default image model, or null.</summary>
  public static ModelRegistry? LocalModels()
  {
    var registry = new ModelRegistry(PackStoreRoot.Resolve());
    return registry.Status(ModelCatalog.SiglipBaseId).State == ModelInstallState.NotInstalled ? null : registry;
  }

  public static float[] Float16Vector(string base64)
  {
    var bytes = Convert.FromBase64String(base64);
    var vector = new float[bytes.Length / 2];
    for (var index = 0; index < vector.Length; index++)
    {
      vector[index] = (float)BitConverter.ToHalf(bytes, index * 2);
    }

    return vector;
  }

  public static JsonDocument ReadReferences(string repoRoot) =>
      JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repoRoot, "testdata", "expected", "ai", "model-references.json")));
}
