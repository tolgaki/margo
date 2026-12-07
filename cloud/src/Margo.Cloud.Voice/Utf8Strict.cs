using System.Text;

namespace Margo.Cloud.Voice;

/// <summary>Strict UTF-8 without a byte order mark.</summary>
internal static class Utf8Strict
{
    internal static readonly Encoding Encoding = new UTF8Encoding(false, throwOnInvalidBytes: true);
}
