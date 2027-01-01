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

    static string[] Ssh(string config, string host)
    {
        // What the real ssh makes of the file, without connecting.
        var start = new ProcessStartInfo("ssh") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-G", "-F", config, host }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error.Result);
        return output.Split('\n');
    }

    [Theory]
    [InlineData(null)]
    [InlineData("# mine\nServerAliveInterval 60\n\n# the office\nHost office\n  User kim\n\nHost *\n  User nobody\n  Port 99\n")]
    [InlineData("Host *\r\n\tUser nobody\r\n\tPort 99")]
    [InlineData("ServerAliveInterval 60")]
    public void ServersGetTheirOwnKeys(string? config)
    {
        var ssh = Path.Combine(folder, ".ssh");
        var path = Path.Combine(ssh, "config");
        if (config is not null) { Directory.CreateDirectory(ssh); File.WriteAllText(path, config); }
        foreach (var (name, port) in new[] { ("home", (int?)null), ("work", 2222) })
        {
            var key = SshKey.Generate(SshKeyType.Ed25519, "pc-" + name, "");
            Assert.Equal(Path.Combine(ssh, name), Desktop.AccountKeys.SaveAs(ssh, key, name, new(name, name + ".example", "me", port)));
        }

        var work = Ssh(path, "work");
        Assert.Contains("hostname work.example", work);
        Assert.Contains("user me", work);
        Assert.Contains("port 2222", work);
        Assert.Contains("identityfile ~/.ssh/work", work);
        Assert.DoesNotContain("identityfile ~/.ssh/home", work);
        Assert.Contains("identitiesonly yes", work);
        if (config?.Contains("Alive") == true) Assert.Contains("serveraliveinterval 60", Ssh(path, "other"));
        if (config?.Contains("office") == true) Assert.Contains("user kim", Ssh(path, "office"));
        if (config is not null)
        {
            // Taking the new blocks out leaves the old file.
            var left = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), @"Host (home|work)\r?\n(    .*\r?\n)+(\r?\n)?", "");
            Assert.Equal(config, config.Contains("Host") ? left : left.TrimEnd());
        }

        var keys = Desktop.AccountKeys.List(ssh);
        Assert.Equal(["home", "work"], keys.Select(k => k.Name));
        Assert.All(keys, k => Assert.True(k is { HasPrivate: true, Type: "Ed25519" }));
        Assert.Equal("pc-work", keys[1].Comment);
        Assert.Equal(("work.example", "me", "2222"), (keys[1].Servers.Single().Address, keys[1].Servers.Single().User, keys[1].Servers.Single().Port));
    }

    [Fact]
    public void ATakenNameOrServerIsRefusedAndNothingStays()
    {
        var key = SshKey.Generate(SshKeyType.Ed25519, "", "");
        File.WriteAllText(Path.Combine(folder, "home.pub"), "mine");
        File.WriteAllText(Path.Combine(folder, "config"), "Host a Work\n");
        Assert.Throws<IOException>(() => Desktop.AccountKeys.SaveAs(folder, key, "home", null));
        Assert.Throws<IOException>(() => Desktop.AccountKeys.SaveAs(folder, key, "work", new("work", "host", "me")));
        // A config ssh cannot read either: the key is taken back.
        File.WriteAllText(Path.Combine(folder, "config"), "Host b\n", System.Text.Encoding.Unicode);
        var before = File.ReadAllBytes(Path.Combine(folder, "config"));
        Assert.Throws<IOException>(() => Desktop.AccountKeys.SaveAs(folder, key, "new", new("new", "host", "me")));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(folder, "config")));
        Assert.Equal(["config", "home.pub"], Directory.GetFiles(folder).Select(f => Path.GetFileName(f)).Order());
    }

    [Theory]
    [InlineData("home", true)]
    [InlineData("github.com", true)]
    [InlineData("", false)]
    [InlineData("-oProxyCommand", false)]
    [InlineData("../home", false)]
    [InlineData("a b", false)]
    [InlineData("home\n", false)]
    [InlineData("config", false)]
    [InlineData("Authorized_keys", false)]
    [InlineData("nul", false)]
    [InlineData("COM1.txt", false)]
    [InlineData("home.pub", false)]
    public void KeyNames(string name, bool good) => Assert.Equal(good, Desktop.AccountKeys.NameProblem(name) is null);

    [Theory]
    [InlineData("192.168.0.10", "me", 22, true)]
    [InlineData("fe80::1", "한글", null, true)]
    [InlineData("host\n    ProxyCommand x", "me", null, false)]
    [InlineData("me@host", "me", null, false)]
    [InlineData("-host", "me", null, false)]
    [InlineData("host", "me you", null, false)]
    [InlineData("host", "me\n", null, false)]
    [InlineData("host", "me", 0, false)]
    public void Servers(string address, string user, int? port, bool good) =>
        Assert.Equal(good, new Desktop.SshServer("home", address, user, port).Problem() is null);

    [Fact]
    public void TheListShowsOnlyPublicKeys()
    {
        var ssh = Directory.CreateDirectory(Path.Combine(folder, ".ssh")).FullName;
        var key = SshKey.Generate(SshKeyType.Ed25519, "내 PC", "");
        var secret = System.Text.Encoding.ASCII.GetString(key.PrivateFile);
        void Put(string name, string text) => File.WriteAllText(Path.Combine(ssh, name), text);
        Put("only.pub", key.PublicLine + "\r\n");
        Put("secret.pub", secret);
        Put("broken.pub", "ssh-rsa AAAA");
        Put("wrong.pub", key.PublicLine.Replace("ssh-ed25519 ", "ssh-rsa "));
        Put("id_ed25519", secret);
        Put("vps", secret);
        Put("known_hosts", "");
        Put("config", $"Host vps backup *.x\n  IdentityFile \"{Path.Combine(ssh, "vps")}\"\nHost=only\n  identityfile=~/.ssh/only # mine\nHost *\n  IdentityFile ~/.ssh/id_ed25519\n");
        var keys = Desktop.AccountKeys.List(ssh);
        Assert.Equal(["id_ed25519", "only", "vps"], keys.Select(k => k.Name));
        Assert.Null(keys[0].PublicLine);
        Assert.Empty(keys[0].Servers);
        Assert.Equal((key.PublicLine, "내 PC", key.Fingerprint, false), (keys[1].PublicLine, keys[1].Comment, keys[1].Fingerprint, keys[1].HasPrivate));
        Assert.Equal("only", keys[1].Servers.Single().Names.Single());
        Assert.Null(keys[2].PublicLine);
        Assert.Equal(["vps", "backup"], keys[2].Servers.Single().Names);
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
