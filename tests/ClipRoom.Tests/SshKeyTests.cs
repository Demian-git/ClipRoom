using System.Diagnostics;
using ClipRoom.Core;
using Xunit;

namespace ClipRoom.Tests;

/// <summary>The real ssh-keygen must read, sign and verify with the keys. It has to be installed.</summary>
public sealed class SshKeyTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(folder, true);

    static (int Code, string Output) Run(string? input, params string[] arguments)
    {
        var start = new ProcessStartInfo("ssh-keygen") { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        if (input is not null) process.StandardInput.Write(File.ReadAllText(input));
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, (output.Result + error).Trim());
    }

    string Save(SshKey key)
    {
        var dir = Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(dir, key.FileName);
        File.WriteAllBytes(path, key.PrivateFile);
        // ssh-keygen refuses a private key that others can read.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }

    void Verify(SshKeyType type, string comment, string passphrase)
    {
        var key = SshKey.Generate(type, comment, passphrase);
        Assert.Equal(passphrase.Length > 0, key.Encrypted);
        var path = Save(key);
        // The public key taken again from the private file is the one shown.
        Assert.Equal((0, key.PublicLine), Run(null, "-y", "-P", passphrase, "-f", path));
        File.WriteAllText(path + ".pub", key.PublicLine + "\n");
        Assert.Contains(key.Fingerprint, Run(null, "-l", "-f", path + ".pub").Output);

        // A real signature, checked against the public key.
        Assert.Equal(0, Run(null, "-p", "-P", passphrase, "-N", "", "-f", path).Code);
        var message = Path.Combine(Path.GetDirectoryName(path)!, "message");
        File.WriteAllText(message, "hello");
        var signed = Run(null, "-Y", "sign", "-n", "file", "-f", path, message);
        Assert.True(signed.Code == 0, signed.Output);
        var signers = Path.Combine(Path.GetDirectoryName(path)!, "signers");
        File.WriteAllText(signers, $"me {key.PublicLine}\n");
        var verified = Run(message, "-Y", "verify", "-n", "file", "-I", "me", "-f", signers, "-s", message + ".sig");
        Assert.True(verified.Code == 0, verified.Output);
    }

    [Fact]
    public void AccountKeysKeepExistingFilesAndRestrictPrivateKey()
    {
        var key = SshKey.Generate(SshKeyType.MlDsa87P384, "pc", "passphrase");
        var path = Path.Combine(folder, key.FileName);
        File.WriteAllText(path, "existing private");
        File.WriteAllText(path + "_2.pub", "existing public");
        var saved = Desktop.AccountKeys.Save(folder, key);
        Assert.Equal(path + "_3", saved);
        Assert.Equal("existing private", File.ReadAllText(path));
        Assert.Equal("existing public", File.ReadAllText(path + "_2.pub"));
        Assert.Equal(key.PrivateFile, File.ReadAllBytes(saved));
        Assert.Equal(key.PublicLine + "\n", File.ReadAllText(saved + ".pub"));
        if (OperatingSystem.IsWindows())
            Assert.True(new FileInfo(saved).GetAccessControl().AreAccessRulesProtected);
        else
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(saved));
    }

    [Fact]
    public void AKeyIsReadFromItsPublicFileOnly()
    {
        var key = SshKey.Generate(SshKeyType.Ed25519, "내 PC", "");
        var secret = System.Text.Encoding.ASCII.GetString(key.PrivateFile);
        string Put(string name, string text) { var path = Path.Combine(folder, name); File.WriteAllText(path, text); return path; }
        var home = Put("home", "not read");
        // No .pub yet.
        Assert.Equal(new(home, null, null, null, null), Desktop.AccountKeys.Read(home));
        var pub = Put("home.pub", key.PublicLine + "\r\n");
        var read = new Desktop.AccountKey(home, key.PublicLine, "Ed25519", "내 PC", key.Fingerprint);
        Assert.Equal("home", read.Name);
        Assert.Equal(read, Desktop.AccountKeys.Read(home));
        Assert.Equal(read, Desktop.AccountKeys.Read(pub));
        // Never what is no public key, above all not a private one under a wrong name.
        foreach (var wrong in new[] { secret, "", "ssh-rsa AAAA", key.PublicLine.Replace("ssh-ed25519 ", "ssh-rsa "), key.PublicLine + "\n" + secret })
            Assert.Null(Desktop.AccountKeys.Read(Put("wrong.pub", wrong)).PublicLine);
        foreach (var type in new[] { SshKeyType.Rsa, SshKeyType.MlDsa87P384 })
        {
            var other = SshKey.Generate(type, "", "");
            Assert.Equal((other.PublicLine, other.Fingerprint), Desktop.AccountKeys.Read(Put("other.pub", other.PublicLine)) is var r ? (r.PublicLine, r.Fingerprint) : default);
        }
    }

    [Fact]
    public void RegisteredKeysSurviveARestart()
    {
        var store = new StateStore(Path.Combine(folder, "state.json"));
        Assert.Empty(store.Load().SshKeys);
        store.Save(store.Load() with { SshKeys = ["/home/me/.ssh/home"] });
        Assert.Equal(["/home/me/.ssh/home"], store.Load().SshKeys);
    }

    [Fact]
    public void AStateFromAnOlderVersionHasNoKeysYet()
    {
        var path = Path.Combine(folder, "state.json");
        new StateStore(path).Save(new SavedState { DeviceName = "pc" });
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        foreach (var name in json.Select(p => p.Key).Where(k => k.StartsWith("ssh", StringComparison.OrdinalIgnoreCase)).ToList()) json.Remove(name);
        File.WriteAllText(path, json.ToJsonString());
        var state = new StateStore(path).Load();
        Assert.Equal("pc", state.DeviceName);
        Assert.Empty(state.SshKeys);
        Assert.Empty(state.SshPublicKeys);
        using var session = Session(path);
        Assert.Empty(session.SshKeys);
    }

    static ClipSession Session(string path) => new(path, "test", "test",
        o => o with { UdpPort = 0, TcpPort = 0, Broadcast = false, Bind = System.Net.IPAddress.Loopback });

    [Theory]
    [InlineData(SshKeyType.Ed25519, "")]
    [InlineData(SshKeyType.Ed25519, "secret")]
    [InlineData(SshKeyType.Rsa, "secret")]
    [InlineData(SshKeyType.MlDsa87P384, "secret")]
    public void APrivateFileGivesItsPublicKeyAndNothingElse(SshKeyType type, string passphrase)
    {
        var key = SshKey.Generate(type, "", passphrase);
        var file = System.Text.Encoding.ASCII.GetString(key.PrivateFile);
        var read = SshPublicKey.FromPrivateFile(file);
        Assert.Equal((key.PublicLine, key.Fingerprint), (read?.Line, read?.Fingerprint));
        Assert.Equal(read, SshPublicKey.FromPrivateFile(file.Replace("\n", "\r\n")));
        Assert.Null(SshPublicKey.Parse(file));
        Assert.Null(SshPublicKey.FromPrivateFile(key.PublicLine));
        Assert.Null(SshPublicKey.FromPrivateFile(file[..(file.Length / 2)]));
        // Cut anywhere inside, it is refused or still the same key, never a crash.
        var body = Convert.FromBase64String(string.Concat(file.Split('\n').Where(l => !l.StartsWith("---"))));
        for (var n = 0; n < Math.Min(body.Length, 400); n++)
        {
            var cut = $"-----BEGIN OPENSSH PRIVATE KEY-----\n{Convert.ToBase64String(body[..n])}\n-----END OPENSSH PRIVATE KEY-----\n";
            Assert.True(SshPublicKey.FromPrivateFile(cut) is not { } other || other == read);
        }
    }

    [Fact]
    public void APhoneKeepsEachPublicKeyOnce()
    {
        var path = Path.Combine(folder, "state.json");
        var (one, two) = (SshKey.Generate(SshKeyType.Ed25519, "one", ""), SshKey.Generate(SshKeyType.Ed25519, "", ""));
        using (var session = Session(path))
        {
            Assert.True(session.AddSshPublicKey("home", SshPublicKey.Parse(one.PublicLine)!));
            Assert.True(session.AddSshPublicKey("git", SshPublicKey.Parse(two.PublicLine)!));
            // The same key from its private file, without the comment.
            Assert.False(session.AddSshPublicKey("again", SshPublicKey.FromPrivateFile(System.Text.Encoding.ASCII.GetString(one.PrivateFile))!));
        }
        using (var session = Session(path))
        {
            Assert.Equal([new("home", one.PublicLine), new("git", two.PublicLine)], session.SshPublicKeys);
            session.RemoveSshPublicKey(new("home", one.PublicLine));
            Assert.Equal("git", session.SshPublicKeys.Single().Name);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("내 암호 🔑")]
    public void CompositeKey(string passphrase)
    {
        var type = SshKeyType.MlDsa87P384;
        var key = SshKey.Generate(type, "내 PC", passphrase);
        Assert.Equal("id_mldsa87_p384", key.FileName);
        Assert.StartsWith("ssh-mldsa87-p384 ", key.PublicLine);
        Assert.EndsWith(" 내 PC", key.PublicLine);
        var blob = Convert.FromBase64String(key.PublicLine.Split(' ')[1]);
        Assert.Equal(4 + "ssh-mldsa87-p384".Length + 4 + 2592 + 4 + 97, blob.Length);
        Assert.Equal(4, blob[^97]); // uncompressed P-384
        Assert.Equal(passphrase.Length > 0, key.Encrypted);
        key.Forget();
        Assert.All(key.PrivateFile, b => Assert.Equal(0, b));

        // Older ssh-keygen versions do not know composite keys.
        var probe = Run(null, "-q", "-t", "mldsa87-p384", "-N", "", "-f", Path.Combine(folder, "probe"));
        if (probe.Output.Contains("unknown key type", StringComparison.OrdinalIgnoreCase)) return;
        Assert.True(probe.Code == 0, probe.Output);
        Verify(type, "내 PC", passphrase);
    }

    [Fact] public void Ed25519() => Verify(SshKeyType.Ed25519, "galaxy-s24", "");
    [Fact] public void Ed25519WithPassphrase() => Verify(SshKeyType.Ed25519, "galaxy-s24", "correct horse");
    [Fact] public void Ed25519WithoutComment() => Verify(SshKeyType.Ed25519, "", "");
    [Fact] public void Ed25519WithKorean() => Verify(SshKeyType.Ed25519, "내 휴대폰", "비밀 암호 🔑");
    [Fact] public void Rsa() => Verify(SshKeyType.Rsa, "galaxy-s24", "");
    [Fact] public void RsaWithPassphrase() => Verify(SshKeyType.Rsa, "galaxy-s24", "correct horse");

    [Fact]
    public void EveryPaddingLength()
    {
        for (var i = 0; i < 17; i++) Verify(SshKeyType.Ed25519, new string('x', i), i % 2 == 0 ? "" : "pw");
    }

    [Fact]
    public void CommentIsOneLine()
    {
        var key = SshKey.Generate(SshKeyType.Ed25519, "  my\tphone\n  2 ", "");
        Assert.EndsWith(" my phone 2", key.PublicLine);
    }

    [Fact]
    public void WrongPassphraseIsRejected()
    {
        var path = Save(SshKey.Generate(SshKeyType.Ed25519, "", "right"));
        Assert.NotEqual(0, Run(null, "-y", "-P", "wrong", "-f", path).Code);
    }

    [Fact]
    public void Ed25519MatchesRfc8032()
    {
        var seed = Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        Assert.Equal("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a", Convert.ToHexStringLower(Core.Ed25519.PublicKey(seed)));
    }

    [Fact]
    public void BlowfishStartsFromPi()
    {
        var words = BcryptPbkdf.Pi.Words;
        Assert.Equal(0x243F6A88u, words[0]);
        Assert.Equal(0x8979FB1Bu, words[17]);
        Assert.Equal(0xD1310BA6u, words[18]);
        Assert.Equal(0x3AC372E6u, words[^1]);
    }
}
