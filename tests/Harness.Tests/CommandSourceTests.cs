using FluentAssertions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Shell.Commands;

using Xunit;

namespace TheKrystalShip.Harness.Tests;

/// <summary>Adding a source the system installs packages from, or trusting the key of one, asks; using what it has does not.</summary>
public class CommandSourceTests
{
    private const string Repo = "https://x.test/linux";
    private const string Line = "deb [signed-by=/etc/apt/keyrings/x.gpg] https://x.test/linux stable main";

    private static readonly CommandPlace Place = new("/work/app", "/work/app", "/home/ana", _ => null);

    private static string[] Met(string command) => [.. CommandRules.Of(command, Place).Met.Select(f => $"{f.Rule}: {f.Title}").Distinct()];

    // The commands that are not asked about as one source, and what each is asked about instead.
    private static void Each(IEnumerable<string> commands) =>
        commands.Select(c => (Command: c, Met: string.Join(", ", Met(c)))).Where(c => c.Met != $"{AlwaysAskRules.Source}: Add a package source").Should().BeEmpty();

    [Theory]
    // Docker for Ubuntu, for Fedora and for CentOS.
    [InlineData("""
        # Add Docker's official GPG key:
        sudo apt update
        sudo apt install ca-certificates curl
        sudo install -m 0755 -d /etc/apt/keyrings
        sudo curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
        sudo chmod a+r /etc/apt/keyrings/docker.asc

        # Add the repository to Apt sources:
        sudo tee /etc/apt/sources.list.d/docker.sources <<EOF
        Types: deb
        URIs: https://download.docker.com/linux/ubuntu
        Suites: $(. /etc/os-release && echo "${UBUNTU_CODENAME:-$VERSION_CODENAME}")
        Components: stable
        Architectures: $(dpkg --print-architecture)
        Signed-By: /etc/apt/keyrings/docker.asc
        EOF

        sudo apt update
        sudo apt install docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
        """)]
    [InlineData("sudo dnf config-manager addrepo --from-repofile https://download.docker.com/linux/fedora/docker-ce.repo && sudo dnf install docker-ce docker-ce-cli containerd.io")]
    [InlineData("sudo dnf -y install dnf-plugins-core\nsudo dnf config-manager --add-repo https://download.docker.com/linux/centos/docker-ce.repo\nsudo dnf install docker-ce")]
    // Node's by hand, for apt and for dnf.
    [InlineData("""
        curl -fsSL https://deb.nodesource.com/gpgkey/nodesource.gpg.key | sudo gpg --dearmor -o /usr/share/keyrings/nodesource.gpg
        echo "deb [signed-by=/usr/share/keyrings/nodesource.gpg] https://deb.nodesource.com/node_22.x nodistro main" | sudo tee /etc/apt/sources.list.d/nodesource.list
        sudo apt-get update && sudo apt-get install -y nodejs
        """)]
    [InlineData("sudo tee /etc/yum.repos.d/nodesource-nodejs.repo > /dev/null <<'EOF'\n[nodesource-nodejs]\nbaseurl=https://rpm.nodesource.com/pub_22.x/nodistro/nodejs/x86_64\ngpgcheck=1\nEOF\nsudo dnf install nodejs -y")]
    public void The_lines_a_guide_gives_to_add_one_ask_once(string lines) => Each([lines]);

    [Theory]
    [InlineData("curl -fsSL https://deb.nodesource.com/setup_22.x -o nodesource_setup.sh && sudo -E bash nodesource_setup.sh")]
    [InlineData("curl -fsSL https://rpm.nodesource.com/setup_22.x -o nodesource_setup.sh && sudo bash nodesource_setup.sh")]
    public void A_downloaded_script_that_adds_one_asks_once_as_what_it_downloads(string lines) =>
        Met(lines).Should().Equal($"{AlwaysAskRules.Download}: Run what it downloads");

    [Fact]
    public void What_is_written_where_a_system_keeps_them_asks() => Each(
    [
        $"echo '{Line}' | sudo tee /etc/apt/sources.list.d/x.list", $"sudo sh -c \"echo '{Line}' >> /etc/apt/sources.list\"", $"cd /etc/apt/sources.list.d && echo '{Line}' > x.list",
        $"echo '{Line}' > \"/etc/apt/sources.list.d/$NAME.list\"", $"echo '{Line}' | sudo dd of=/etc/apt/sources.list.d/x.list",
        "sudo cp x.repo /etc/yum.repos.d/", "sudo cp x.repo /etc/yum.repos.d/y.repo", "sudo mv repos/*.repo /etc/zypp/repos.d/", "sudo rsync -a repos/ /etc/yum.repos.d/", "sudo cp -r repos/. /etc/yum.repos.d",
        "sudo install -m 644 x.gpg /etc/apt/trusted.gpg.d/", "sudo ln -s /opt/x/x.sources /etc/apt/sources.list.d/x.sources", "scp box:x.repo /etc/yum.repos.d/", "scp -r box:repos/. /etc/yum.repos.d/",
        $"sudo curl -o /etc/yum.repos.d/x.repo {Repo}/x.repo", $"sudo wget -P /etc/yum.repos.d/ {Repo}/x.repo", $"sudo wget -O /etc/apt/trusted.gpg.d/x.asc {Repo}/key", $"curl {Repo}/key | sudo gpg --dearmor -o /etc/apt/keyrings/x.gpg",
        "sudo sed -i 's|archive.ubuntu.com|x.test|g' /etc/apt/sources.list", "sudo sed -i.bak -e 's/^#//' -e '$ a Server = https://x.test/$arch' /etc/pacman.conf", "sudo sed -i \"s/^Server.*/Server = $(some-tool)/\" /etc/pacman.d/mirrorlist",
        "printf '[x]\\nServer = https://x.test/$arch\\n' | sudo tee -a /etc/pacman.conf", "echo https://x.test/alpine >> /etc/apk/repositories", "ssh box \"echo '" + Line + "' | sudo tee /etc/apt/sources.list.d/x.list\"",
    ]);

    [Fact]
    public void A_program_that_adds_one_or_trusts_its_key_asks() => Each(
    [
        "sudo add-apt-repository -y ppa:x/y", "sudo add-apt-repository \"deb https://x.test/linux jammy stable\"", "sudo add-apt-repository --ppa x/y", "sudo add-apt-repository \"$REPOSITORY\"",
        $"sudo yum-config-manager --add-repo={Repo}/x.repo", $"sudo dnf install --repofrompath=x,{Repo} y", "sudo dnf copr enable -y x/y", "sudo dnf -y --releasever 41 copr enable x/y",
        $"sudo zypper ar {Repo} x", $"sudo zypper -n --root /mnt addrepo -f {Repo} x", $"sudo zypper --plus-repo {Repo} in y", "brew tap x/y", $"brew tap homebrew/x {Repo}", $"flatpak remote-add --user --if-not-exists x {Repo}/x.flatpakrepo",
        "sudo apt-key add key.asc", $"sudo rpm --import {Repo}/key && curl -s {Repo}/key | sudo apt-key add -", "sudo apt-key adv --keyserver keys.x.test --recv-keys 0123ABCD", $"sudo rpm --import {Repo}/key", "sudo pacman-key --recv-keys 0123ABCD && sudo pacman-key --lsign-key 0123ABCD",
    ]);

    [Fact]
    public async Task A_long_edit_is_read_once_from_its_start_to_its_end()
    {
        var edits = new[] { $"1{new string(' ', 200_000)}x", $"s|a|{new string('|', 200_000)}x", $"{new string('1', 200_000)}x", $"/a/,{new string('1', 200_000)} x" };

        var met = await Task.Run(() => edits.Select(e => string.Join(", ", Met($"sudo sed -i '{e}' /etc/pacman.conf"))).ToList()).WaitAsync(TimeSpan.FromSeconds(30));

        met.Should().AllBe($"{AlwaysAskRules.Source}: Add a package source");
    }

    [Fact]
    public void Using_reading_and_taking_away_what_the_system_has_does_not() => new[]
    {
        "sudo apt install vim", "sudo apt update", "sudo apt install -y docker-ce", "sudo dnf install -y docker-ce", "sudo zypper in ar",
        "sudo add-apt-repository universe", "sudo add-apt-repository -y -c multiverse", "sudo add-apt-repository --remove ppa:x/y", "sudo dnf config-manager --set-enabled crb", "sudo dnf config-manager setopt crb.enabled=1",
        "sudo dnf copr disable x/y", "dnf repolist", "sudo zypper lr -u", "sudo zypper rr x", "brew tap", "brew tap homebrew/cask", "brew untap x/y", "flatpak remotes", "apt-key list", "sudo pacman-key --init && sudo pacman-key --populate",
        "cat /etc/apt/sources.list /etc/apt/sources.list.d/*.list", "grep -r x.test /etc/apt", "sudo cp /etc/apt/sources.list /etc/apt/sources.list.bak", "sudo cp /etc/yum.repos.d/x.repo ~/", "sudo cp /etc/pacman.conf /tmp/",
        "sudo mv /etc/yum.repos.d/x.repo /etc/yum.repos.d/x.repo.off", "sudo install -m 0755 -d /etc/apt/keyrings", "sudo install -d /etc/apt/keyrings /etc/apt/sources.list.d", "sudo cp x.hook /etc/pacman.d/hooks/",
        "sudo sed -i '/x.test/d' /etc/apt/sources.list", "sudo sed -i '/\\[multilib\\]/,/Include/s/^#//' /etc/pacman.conf", "sudo sed -i 's/^#ParallelDownloads.*/ParallelDownloads = 10/; s/^#Color/Color/' /etc/pacman.conf",
        "sudo sed -i 's/enabled=0/enabled=1/' /etc/yum.repos.d/x.repo", "sed -n 's/^deb //p' /etc/apt/sources.list", "echo 'Acquire::Retries \"3\";' | sudo tee /etc/apt/apt.conf.d/80-retries", "echo x > sources.list",
    }.Select(c => (Command: c, Met: string.Join(", ", Met(c)))).Where(c => c.Met.Length > 0).Should().BeEmpty();
}
