// Copyright 2026 Entex Interactive

using System.Net;
using System.Runtime.CompilerServices;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Parallel.Core.Backends
{
    /// <summary>
    /// A vault in an S3 compatible bucket (AWS, Storj, Wasabi, MinIO, ...).
    /// <para>S3 PUTs are atomic: an object only becomes visible once it is completely uploaded.</para>
    /// </summary>
    public sealed class S3Backend : IBackend
    {
        private readonly AmazonS3Client _client;
        private readonly string _bucket;
        private readonly string _prefix;

        public S3Backend(string endpoint, string bucket, string prefix, string accessKey, string secretKey, string? region, bool forcePathStyle)
        {
            AmazonS3Config config = new()
            {
                ServiceURL = endpoint,
                ForcePathStyle = forcePathStyle,
                UseHttp = endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase),
            };
            if (!string.IsNullOrEmpty(region)) config.AuthenticationRegion = region;

            _client = new AmazonS3Client(new BasicAWSCredentials(accessKey, secretKey), config);
            _bucket = bucket;
            _prefix = string.IsNullOrEmpty(prefix) ? string.Empty : prefix.Trim('/') + "/";
        }

        public string Location => $"s3://{_bucket}/{_prefix}";

        private string Key(FileKind kind, string name) => _prefix + BackendLayout.RelativePath(kind, name);

        public async Task PutAsync(FileKind kind, string name, ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            if (await StatAsync(kind, name, ct) != null) return;

            using MemoryStream ms = new(data.ToArray(), writable: false);
            await _client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = _bucket,
                Key = Key(kind, name),
                InputStream = ms,
                AutoCloseStream = false,
                ContentType = "application/octet-stream",
            }, ct);
        }

        public async Task<byte[]> GetAsync(FileKind kind, string name, long offset = 0, int length = -1, CancellationToken ct = default)
        {
            GetObjectRequest request = new() { BucketName = _bucket, Key = Key(kind, name) };
            if (length >= 0)
            {
                if (length == 0) return [];
                request.ByteRange = new ByteRange(offset, offset + length - 1);
            }
            else if (offset > 0)
            {
                request.ByteRange = new ByteRange($"bytes={offset}-");
            }

            try
            {
                using GetObjectResponse response = await _client.GetObjectAsync(request, ct);
                using MemoryStream ms = new();
                await response.ResponseStream.CopyToAsync(ms, ct);
                byte[] result = ms.ToArray();
                if (length >= 0 && result.Length != length) throw new IOException($"Short read from {request.Key}");
                return result;
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw new BackendFileNotFoundException(request.Key);
            }
        }

        public async Task<long?> StatAsync(FileKind kind, string name, CancellationToken ct = default)
        {
            try
            {
                GetObjectMetadataResponse response = await _client.GetObjectMetadataAsync(_bucket, Key(kind, name), ct);
                return response.ContentLength;
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }

        public async IAsyncEnumerable<BackendEntry> ListAsync(FileKind kind, [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (kind == FileKind.Config) yield break;

            ListObjectsV2Request request = new()
            {
                BucketName = _bucket,
                Prefix = _prefix + BackendLayout.Folder(kind) + "/",
            };

            while (true)
            {
                ListObjectsV2Response response = await _client.ListObjectsV2Async(request, ct);
                foreach (S3Object obj in response.S3Objects ?? [])
                {
                    string name = obj.Key[(obj.Key.LastIndexOf('/') + 1)..];
                    if (!BackendLayout.IsListedName(name)) continue;
                    yield return new BackendEntry(name, obj.Size ?? 0);
                }

                if (response.IsTruncated != true) break;
                request.ContinuationToken = response.NextContinuationToken;
            }
        }

        public async Task DeleteAsync(FileKind kind, string name, CancellationToken ct = default)
        {
            await _client.DeleteObjectAsync(_bucket, Key(kind, name), ct);
        }

        public ValueTask DisposeAsync()
        {
            _client.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
