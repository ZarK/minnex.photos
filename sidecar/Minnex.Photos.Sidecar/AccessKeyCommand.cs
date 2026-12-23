namespace Minnex.Photos.Sidecar;

/// <summary>
/// <c>access-key</c>: prints the key that other devices open the library with, which the engine keeps in the OS
/// credential store; <c>access-key renew</c> replaces it, after which every device must open the new link. Both take
/// the engine's <c>--data</c> option for another library folder.
/// </summary>
internal static class AccessKeyCommand
{
  public const string CommandName = "access-key";

  public static int Run(string[] args, ICredentialStore store, TextWriter output, TextWriter error)
  {
    var renew = args.Length > 0 && args[0] == "renew";
    var rest = renew ? args[1..] : args;
    if (rest.Length > 0 && !(rest.Length == 2 && rest[0] == LibraryLocation.DataOption))
    {
      error.WriteLine($"Use: {CommandName} [renew] [{LibraryLocation.DataOption} <library folder>]");
      return 2;
    }

    var location = LibraryLocation.Resolve(rest.Length == 2 ? rest[1] : null);
    if (location.Folders is not { } folders)
    {
      error.WriteLine(location.Problem);
      return 2;
    }

    try
    {
      if (renew)
      {
        var renewed = AccessKey.Renew(store, folders.Data);
        output.WriteLine(renewed.Text);
        error.WriteLine($"The access key of the library in {folders.Data} is new. A running engine stops taking the old key within {AccessKeySource.RereadAfter.TotalSeconds:0} seconds. Every device must open the library with the new key.");
        return 0;
      }

      if (AccessKey.Find(store, folders.Data) is not { } key)
      {
        error.WriteLine($"The library in {folders.Data} has no access key yet. The engine makes one when it serves the library to other devices (MINNEX_ALLOW_EXTERNAL_BINDING=1).");
        return 1;
      }

      output.WriteLine(key.Text);
      return 0;
    }
    catch (CredentialStoreException ex)
    {
      error.WriteLine(ex.Message);
      return 2;
    }
  }
}
