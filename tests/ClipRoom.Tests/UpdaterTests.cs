using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ClipRoom.Core;
using Xunit;

namespace ClipRoom.Tests;

public sealed class UpdaterTests : IDisposable
{
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly HttpListener server = new();
    readonly Dictionary<string, byte[]> files = [];
    readonly string url, folder = Directory.CreateTempSubdirectory().FullName;

    public UpdaterTests()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();
        server.Prefixes.Add(url);
        server.Start();
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                var c = await server.GetContextAsync();
                if (files.TryGetValue(c.Request.Url!.AbsolutePath[1..], out var body)) c.Response.OutputStream.Write(body);
                else c.Response.StatusCode = 404;
                c.Response.Close();
            }
        });
    }

    Updater Release(string version, byte[] exe, ECDsa? signer = null)
    {
        files[$"download/v{version}/ClipRoom.exe"] = exe;
        files["latest/download/update.txt"] = Encoding.UTF8.GetBytes($"{version}\n{Convert.ToHexString(SHA256.HashData(exe)).ToLower()}  ClipRoom.exe\n");
        files["latest/download/update.txt.sig"] = (signer ?? key).SignData(files["latest/download/update.txt"], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return new Updater("ClipRoom.exe", url, key.ExportSubjectPublicKeyInfo());
    }

    [Fact]
    public async Task A_signed_newer_version_is_downloaded()
    {
        var exe = RandomNumberGenerator.GetBytes(300_000);
        var updater = Release("99.1.0", exe);
        var update = await updater.CheckAsync();
        Assert.Equal(new Version(99, 1, 0), update!.Version);
        var path = Path.Combine(folder, "new.exe");
        await updater.DownloadAsync(update, path);
        Assert.Equal(exe, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task The_same_or_an_older_version_is_no_update()
    {
        Assert.Null(await Release(Updater.Current.ToString(), [1]).CheckAsync());
        Assert.Null(await Release("0.0.1", [1]).CheckAsync());
    }

    [Fact]
    public async Task Forged_releases_are_refused()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await Assert.ThrowsAsync<InvalidDataException>(() => Release("99.0.0", [1], other).CheckAsync());

        var updater = Release("99.0.0", [1, 2, 3]);
        var update = await updater.CheckAsync();
        files["download/v99.0.0/ClipRoom.exe"] = [6, 6, 6];
        var path = Path.Combine(folder, "bad.exe");
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(update!, path));
        Assert.Empty(Directory.GetFiles(folder));
    }

    public void Dispose()
    {
        server.Close();
        key.Dispose();
        Directory.Delete(folder, true);
    }
}
