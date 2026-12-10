/// <summary>
/// Locates the security identifier (SID) of a certificate, as used by the "SID in certificate"
/// strong certificate mappings (KB5014754) and the Issuer/SID altSecurityIdentities value.
///
/// Two formats are supported:
/// * The NTDS CA security extension, szOID_NTDS_CA_SECURITY_EXT (OID 1.3.6.1.4.1.311.25.2), added by
///   Enterprise CAs. The extension holds an otherName with the type-id szOID_NTDS_OBJECTSID
///   (OID 1.3.6.1.4.1.311.25.2.1) and the SID as an octet string, see [MS-WCCE] 2.2.2.7.7.4.
/// * The SID as a URI in the subject alternative name, "URL=tag:microsoft.com,2022-09-14:sid:&lt;SID&gt;".
///
/// .EXAMPLE
/// $cert = Get-Item cert:\CurrentUser\My\1234567890
/// [powershellYK.support.CertificateSid]::FromCertificate($cert)
/// Returns the SID of the certificate, or $null if the certificate doesn't contain one.
/// </summary>

// Imports
using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace powershellYK.support
{
    // Utility class for locating the security identifier (SID) in certificates
    public class CertificateSid
    {
        // szOID_NTDS_CA_SECURITY_EXT, the extension added by Enterprise CAs containing the objectSid of the account
        internal const string NtdsCaSecurityExtensionOid = "1.3.6.1.4.1.311.25.2";

        // subjectAltName
        internal const string SubjectAlternativeNameOid = "2.5.29.17";

        // A SID stored as a URI in the subject alternative name, "tag:microsoft.com,2022-09-14:sid:S-1-5-21-..."
        private static readonly Regex SidUriPattern = new(@"[:;]sid:(?<sid>S-\S+)$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        // A well formed SID, for example S-1-5-21-3115709231-3062884184-850958272-1104
        // The identifier authority is followed by one to fifteen sub authorities
        private static readonly Regex SidPattern = new(@"^S-1-\d+(?:-\d+){1,15}$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        // Get the SID of a certificate, or null if the certificate doesn't contain one
        public static string? FromCertificate(X509Certificate2 certificate)
        {
            return FromExtensions(certificate.Extensions);
        }

        // Search the extensions of a certificate for a SID, the NTDS CA security extension takes precedence
        public static string? FromExtensions(X509ExtensionCollection extensions)
        {
            string? sid = SidFromExtensions(extensions, NtdsCaSecurityExtensionOid);
            if (sid is not null)
            {
                return sid;
            }

            // The SID may also be present in the subject alternative name, as a URI or as an otherName
            return SidFromExtensions(extensions, SubjectAlternativeNameOid);
        }

        // Return the SID of the first extension with the given oid that contains one
        private static string? SidFromExtensions(X509ExtensionCollection extensions, string oid)
        {
            foreach (X509Extension extension in extensions.Cast<X509Extension>())
            {
                if (string.Equals(extension.Oid?.Value, oid, StringComparison.OrdinalIgnoreCase))
                {
                    string? sid = SidFromAsn1(extension.RawData);
                    if (sid is not null)
                    {
                        return sid;
                    }
                }
            }

            return null;
        }

        // Walk a DER encoded structure and return the first element that contains a SID
        internal static string? SidFromAsn1(byte[] data)
        {
            foreach (byte[] content in ReadAsn1Strings(data))
            {
                string? sid = SidFromValue(content);
                if (sid is not null)
                {
                    return sid;
                }
            }

            return null;
        }

        // Walk a DER encoded structure and return the content of all elements that may hold a string
        private static IEnumerable<byte[]> ReadAsn1Strings(byte[] data)
        {
            foreach ((byte tag, byte[] content) in ReadAsn1Elements(data))
            {
                if ((tag & 0x20) == 0x20)
                {
                    // Constructed, look for strings inside the content
                    foreach (byte[] inner in ReadAsn1Strings(content))
                    {
                        yield return inner;
                    }
                }
                else if (IsStringTag(tag))
                {
                    yield return content;
                }
            }
        }

        // Split a DER encoded stream into tag and content pairs
        private static IEnumerable<(byte tag, byte[] content)> ReadAsn1Elements(byte[] data)
        {
            int position = 0;

            while (position < data.Length)
            {
                byte tag = data[position++];

                // High tag number form, the remaining tag octets have the high bit set
                if ((tag & 0x1F) == 0x1F)
                {
                    while (position < data.Length && (data[position] & 0x80) == 0x80)
                    {
                        position++;
                    }
                }

                if (position >= data.Length)
                {
                    yield break;
                }

                // Decode the length, short form or long form
                int length = data[position++];
                if ((length & 0x80) == 0x80)
                {
                    int lengthOctets = length & 0x7F;
                    if (lengthOctets == 0 || lengthOctets > 4 || position + lengthOctets > data.Length)
                    {
                        yield break;
                    }
                    length = 0;
                    for (int index = 0; index < lengthOctets; index++)
                    {
                        length = (length << 8) | data[position++];
                    }
                }

                if (length < 0 || position + length > data.Length)
                {
                    yield break;
                }

                byte[] content = new byte[length];
                Array.Copy(data, position, content, 0, length);
                position += length;

                yield return (tag, content);
            }
        }

        // Check if a primitive tag may hold the string representation of a SID
        private static bool IsStringTag(byte tag)
        {
            // Context specific tags, used by GeneralName, for example [6] for a URI
            if ((tag & 0xC0) == 0x80)
            {
                return true;
            }

            // Universal string types, including the OCTET STRING used by szOID_NTDS_OBJECTSID
            return tag is 0x04 or 0x07 or 0x0C or 0x12 or 0x13 or 0x14 or 0x15 or 0x16 or 0x17 or 0x18 or 0x19 or 0x1B or 0x1C or 0x1E;
        }

        // Convert the content of an element to a SID, or null if it doesn't contain one
        private static string? SidFromValue(byte[] value)
        {
            if (value.Length == 0)
            {
                return null;
            }

            // A binary encoded SID, [MS-DTYP] 2.4.2
            if (IsBinarySid(value))
            {
                return BinarySidToString(value);
            }

            string candidate = Encoding.UTF8.GetString(value).Trim();

            string? sid = CanonicalSid(candidate);
            if (sid is not null)
            {
                return sid;
            }

            // A SID carried by a URI in the subject alternative name
            Match uriMatch = SidUriPattern.Match(candidate);
            if (uriMatch.Success)
            {
                return CanonicalSid(uriMatch.Groups["sid"].Value);
            }

            return null;
        }

        // Verify that a string is a SID and return it in the canonical form
        private static string? CanonicalSid(string candidate)
        {
            if (!SidPattern.IsMatch(candidate))
            {
                return null;
            }

            // Skip the "S-" prefix, the remaining values are the revision, the identifier authority and the sub authorities
            foreach (string part in candidate[2..].Split('-', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!uint.TryParse(part, out _))
                {
                    return null;
                }
            }

            return candidate.ToUpperInvariant();
        }

        // Check if the content is a binary encoded SID, [MS-DTYP] 2.4.2
        private static bool IsBinarySid(byte[] value)
        {
            if (value.Length < 8 || value[0] != 0x01)
            {
                return false;
            }

            int subAuthorityCount = value[1];
            return value.Length == 8 + (4 * subAuthorityCount);
        }

        // Convert a binary encoded SID, [MS-DTYP] 2.4.2, to the string representation
        private static string BinarySidToString(byte[] value)
        {
            int subAuthorityCount = value[1];

            // Identifier authority, a 48 bit big endian value
            ulong identifierAuthority = 0;
            for (int index = 2; index < 8; index++)
            {
                identifierAuthority = (identifierAuthority << 8) | value[index];
            }

            StringBuilder sid = new($"S-1-{identifierAuthority}");
            for (int index = 0; index < subAuthorityCount; index++)
            {
                // Sub authorities are little endian values
                uint subAuthority =
                    (uint)(value[8 + (index * 4)] |
                    (value[9 + (index * 4)] << 8) |
                    (value[10 + (index * 4)] << 16) |
                    (value[11 + (index * 4)] << 24));

                sid.Append('-').Append(subAuthority);
            }

            return sid.ToString();
        }
    }
}
