using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vernext.Internal;

namespace Vernext;

/// <summary>
/// 编解码单响应签名清单，对原始 UTF-8 字节执行 SHA-256 / ECDSA P-256 P1363 签名。
/// </summary>
public static class UpdateManifestCodec
{
    /// <summary>
    /// SubjectPublicKeyInfo 中的椭圆曲线公钥算法标识。
    /// </summary>
    private const string EcPublicKeyOid = "1.2.840.10045.2.1";

    /// <summary>
    /// 默认签名协议使用的 P-256 命名曲线标识。
    /// </summary>
    private const string P256Oid = "1.2.840.10045.3.1.7";

    /// <summary>
    /// 验证清单字段并使用调用方持有的 P-256 私钥生成签名响应。
    /// </summary>
    /// <param name="manifest">待签名的发布快照。</param>
    /// <param name="key">借用的命名 P-256 签名密钥，不由本方法释放。</param>
    /// <returns>包含原始清单字节和 64 字节签名的 UTF-8 JSON。</returns>
    public static byte[] Sign(UpdateManifest manifest, ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Validate(manifest);
        var curve = key.ExportParameters(false).Curve;
        if (!curve.IsNamed || curve.Oid?.Value != P256Oid)
            throw new CryptographicException("The manifest requires a named ECDSA P-256 key.");
        var payload = JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJsonContext.Default.UpdateManifest);
        var signature = key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return JsonSerializer.SerializeToUtf8Bytes(
            new SignedManifestEnvelope(payload, signature), ManifestJsonContext.Default.SignedManifestEnvelope);
    }

    /// <summary>
    /// 先验证响应中的原始清单字节，再解析并验证字段；不从响应取得可信公钥。
    /// </summary>
    /// <param name="response">不超过 1 MiB 的 UTF-8 签名响应。</param>
    /// <param name="publicKeyPem">由可信构建或本地配置提供的命名 P-256 PUBLIC KEY PEM。</param>
    /// <returns>已验证发布者签名的清单；调用方仍须核对预期应用、渠道与 RID。</returns>
    /// <exception cref="CryptographicException">签名、密钥或签名字节格式不符合要求。</exception>
    /// <exception cref="InvalidDataException">清单格式、大小或字段不符合要求。</exception>
    /// <exception cref="JsonException">JSON 格式错误或缺少必需字段，包括可空的 latest。</exception>
    public static UpdateManifest Verify(ReadOnlySpan<byte> response, string publicKeyPem)
    {
        if (response.Length > 1024 * 1024) throw new InvalidDataException("The signed manifest exceeds its size limit.");
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPem);
        var envelope = JsonSerializer.Deserialize(response, ManifestJsonContext.Default.SignedManifestEnvelope)
            ?? throw new InvalidDataException("The signed manifest is empty.");
        using var key = ImportVerificationKey(publicKeyPem);
        if (envelope.Payload is null || envelope.Signature is not { Length: 64 } ||
            !key.VerifyData(envelope.Payload, envelope.Signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("The update manifest signature is not trusted.");
        var manifest = JsonSerializer.Deserialize(envelope.Payload, ManifestJsonContext.Default.UpdateManifest)
            ?? throw new InvalidDataException("The update manifest is empty.");
        Validate(manifest);
        return manifest;
    }

    /// <summary>
    /// 导入默认签名协议的公钥，创建检查器与验证清单共用此格式和曲线规则。
    /// </summary>
    /// <param name="publicKeyPem">以单个 PUBLIC KEY 块表示的命名 P-256 SubjectPublicKeyInfo。</param>
    /// <returns>由调用方释放的验签密钥。</returns>
    /// <exception cref="CryptographicException">公钥格式、算法或曲线不符合要求。</exception>
    internal static ECDsa ImportVerificationKey(string publicKeyPem)
    {
        var pem = publicKeyPem.AsSpan().Trim();
        if (!PemEncoding.TryFind(pem, out var fields) || pem[fields.Location].Length != pem.Length ||
            !pem[fields.Label].SequenceEqual("PUBLIC KEY"))
            throw new CryptographicException("The update signing public key must be a single PUBLIC KEY PEM block.");

        byte[] encoded;
        try
        {
            encoded = Convert.FromBase64String(pem[fields.Base64Data].ToString());
            // 导入前检查编码中的命名曲线，避免显式参数的接受范围随系统密码提供器变化。
            var algorithm = new AsnReader(encoded, AsnEncodingRules.DER).ReadSequence().ReadSequence();
            if (algorithm.ReadObjectIdentifier() != EcPublicKeyOid || algorithm.ReadObjectIdentifier() != P256Oid || algorithm.HasData)
                throw new CryptographicException("The update signing public key must use named ECDSA P-256.");
        }
        catch (Exception error) when (error is AsnContentException or FormatException)
        {
            throw new CryptographicException("The update signing public key must be a named ECDSA P-256 SubjectPublicKeyInfo.", error);
        }

        var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(encoded, out var consumed);
            if (consumed != encoded.Length) throw new CryptographicException("The update signing public key has trailing data.");
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 校验清单的身份、版本和归档元数据。检查器用实际清单地址解析下载 URL。
    /// </summary>
    private static void Validate(UpdateManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (string.IsNullOrWhiteSpace(manifest.AppId) || string.IsNullOrWhiteSpace(manifest.Channel) ||
            string.IsNullOrWhiteSpace(manifest.Rid))
            throw new InvalidDataException("The update manifest contains invalid identity fields.");
        if (manifest.MinimumSupportedVersion is { } minimum)
            _ = UpdateVersion.Compare(minimum, minimum);
        if (manifest.Latest is not { } publication) return;
        if (publication.Artifact is not { Size: > 0 } artifact || string.IsNullOrWhiteSpace(artifact.Url))
            throw new InvalidDataException("The update manifest requires an artifact URL and a positive size.");
        _ = UpdateVersion.Compare(publication.Version, publication.Version);
        _ = Sha256Value.Normalize(artifact.Sha256);
    }
}

/// <summary>
/// 将原始清单字节与对应签名放在同一个响应中；验签使用原字节而非重新序列化结果。
/// </summary>
/// <param name="Payload">待验签的原始清单 UTF-8 字节，JSON 中以 Base64 表达。</param>
/// <param name="Signature">对 Payload 计算的 ECDSA P-256 签名，采用 IEEE P1363 格式。</param>
internal sealed record SignedManifestEnvelope(byte[] Payload, byte[] Signature);

/// <summary>
/// 为签名信封及其清单生成静态 JSON 元数据。
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UpdateManifest))]
[JsonSerializable(typeof(SignedManifestEnvelope))]
internal sealed partial class ManifestJsonContext : JsonSerializerContext;
