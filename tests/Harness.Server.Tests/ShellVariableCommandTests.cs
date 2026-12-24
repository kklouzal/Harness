using Xunit;

namespace Harness.Server.Tests;

// Command names from a variable: which the analysis may resolve, and which stay unknown. What each text does was
// checked with bash 5.2 and dash 0.5.12, with a function in the place of git that prints its arguments.
public sealed class ShellVariableCommandTests
{
    private static string[] Commands(BashAnalysis analysis) =>
        analysis.Commands.Select(command => string.Join(' ', command.Argv.Select(word => word.Literal ?? $"<{word.Source}>"))).ToArray();

    // Each of these runs git push. The analysis must see that command, or say that it cannot know the name.
    [Theory]
    [InlineData("x=git; x=ls & wait; $x push")]
    [InlineData("readonly x=git\nx=ls\n$x push")]
    [InlineData("declare -r x=git\nx=ls\n$x push")]
    [InlineData("REPLY=ls; read <<< git; $REPLY push")]
    [InlineData("MAPFILE=ls; mapfile <<< git; $MAPFILE push")]
    [InlineData("_=ls; : git; $_ push")]
    [InlineData("BASH_REMATCH=ls; [[ git =~ git ]]; $BASH_REMATCH push")]
    [InlineData("FUNCNAME=ls; git() { command $FUNCNAME push; }; git")]
    [InlineData("sh -c 'x=ls; x=git :; $x push'")]
    [InlineData("set -o posix; x=ls; x=git :; $x push")]
    [InlineData("shopt -s extglob; x='@(git)'\n$x push")]
    [InlineData("x=git\n: $((1/0)); x=ls\n$x push")]
    [InlineData("x=git\nexport x=ls y=$((1/0))\n$x push")]
    [InlineData("x=/usr/bin/git\nx=$((1/0))/ls\n$x push")]
    [InlineData("x=ls; time x=git; $x push")]
    [InlineData("x=ls; time -p x=git; $x push")]
    [InlineData("x=ls; ! x=git; $x push")]
    [InlineData("time x=1 git push")]
    [InlineData("! x=1 git push")]
    [InlineData("x=ls; read x[0] <<< git; $x push")]
    [InlineData("x=ls; read {x,y} <<< 'git push'; $x push")]
    [InlineData("x=ls; declare {x,y}=git; $x push")]
    [InlineData("x=ls; command declare {x,y}=git; $x push")]
    [InlineData("x=ls; printf -v x[0] git; $x push")]
    [InlineData("x=ls; unset \"x\"; $x git push")]
    [InlineData("x=ls; unset {x,y}; $x git push")]
    [InlineData("x=ls; unset x[0]; $x git push")]
    [InlineData("x=; $x git push")]
    [InlineData(": $((1/0)); x=ls\n$x git push")]
    [InlineData("UID=1; x=ls\n$x git push")]
    [InlineData("f() { :; }; x=ls; x=git f; $x push")]
    [InlineData("x='git push'; local x=ls; $x")]
    [InlineData("x=ls; x=g\\\nit; $x push")]
    [InlineData("x=ls; export x=g\\\nit; $x push")]
    [InlineData("xy=ls; x\\\ny=git; $xy push")]
    [InlineData("c=ls; cd=git; \"$c\\\nd\" push")]
    [InlineData("x=; $x$x git push")]
    [InlineData("x=; sudo $x$x git push")]
    [InlineData("x='git push '; y=origin; $x$y")]
    [InlineData("f() { $1main; }; f 'git push '")]
    [InlineData("IFS=:; r=read; x=ls; \"$r\" x <<< git; \"$x\" push")]
    [InlineData("x=git; x=ls \\\n& wait; $x push")]
    [InlineData("export x=git; bash -c 'readonly x\nx=ls\n$x push'")]
    [InlineData("x=ls; t='read x'; $t <<< git; $x push")]
    [InlineData("x=ls; t='eval x=git'; $t; $x push")]
    [InlineData("y=ls; x='ls y=git'; command export z=$x; $y push")]
    [InlineData("x=ls; set -- 1 x=git; command export z=\"$@\"; $x push")]
    [InlineData("y=ls; i='0] y z'; read x[$i] <<< 'a git'; $y push")]
    [InlineData("x=; y=x; : ${!y:=git}; $x push")]
    [InlineData("set -k; x=ls; f() { $x push; }; f x=git")]
    [InlineData("bash -o keyword -c 'x=ls; f() { $x push; }; f x=git'")]
    [InlineData("bash -kc 'x=ls; f() { $x push; }; f x=git'")]
    [InlineData("f() { \"$@\"; }; x=ls; f read x <<< git; $x push")]
    [InlineData("f() { $1 $2=git; }; x=ls; f export x; $x push")]
    [InlineData("f() { \"$@\"; $1 push; }; f set -- git")]
    [InlineData("sh <<EOF\nx=git; \\$x push\nEOF")]
    [InlineData("sh <<EOF\ng\\\\it push\nEOF")]
    public void AVariableTheShellChangesIsNeverTakenForItsFirstValue(string command) => AssertPushIsSeen(command);

    // Each of these runs git push too, through the variable of a loop.
    [Theory]
    [InlineData("for c in git; do $c push; done")]
    [InlineData("for c in ls git node; do \"$c\" push; done")]
    [InlineData("for c in ls git\ndo\n  ${c} push\ndone")]
    [InlineData("for c in ls 'git push'; do $c; done")]
    [InlineData("for c in ''; do $c git push; done")]
    [InlineData("for c in gi; do \"${c}t\" push; done")]
    [InlineData("for c in gi\\\nt; do $c push; done")]
    [InlineData("for c in ls \\\n g\"it\"; do $c push; done")]
    [InlineData("for a in g x; do for b in it ls; do $a$b push; done; done")]
    [InlineData("for c in git; do sudo $c push; done")]
    [InlineData("for c in sudo; do $c git push; done")]
    [InlineData("for c in ls; do sh -c \"$c; git push\"; done")]
    [InlineData("for c in sh; do $c -c 'git push'; done")]
    [InlineData("for c in f; do f() { git push; }; $c; done")]
    [InlineData("for c in ls git; do echo \"$($c push)\"; done")]
    [InlineData("for c in ls git; do ($c push) | cat & done")]
    // The variable has another value than the words of the loop around it.
    [InlineData("for c in ls; do c=git; $c push; done")]
    [InlineData("for c in ls; do read c <<< git; $c push; done")]
    [InlineData("for c in ls; do read c[0] <<< git; $c push; done")]
    [InlineData("for c in ls; do c[0]=git; $c push; done")]
    [InlineData("for c in gi; do c+=t; $c push; done")]
    [InlineData("for c in ls; do printf -v c git; $c push; done")]
    [InlineData("for c in ls; do printf -v \"c\" git; $c push; done")]
    [InlineData("for c in ls; do mapfile c <<< git; $c push; done")]
    [InlineData("for c in ls; do unset c; $c git push; done")]
    [InlineData("for c in ls; do declare c=git; $c push; done")]
    [InlineData("for c in ls; do export {c,d}=git; $c push; done")]
    [InlineData("for c in ls; do time c=git; $c push; done")]
    [InlineData("for c in ls; do c=git :; $c push; done")]
    [InlineData("for c in ls; do n=c; read $n <<< git; $c push; done")]
    [InlineData("for c in ls; do eval c=git; $c push; done")]
    [InlineData("for c in ls; do for r in eval; do $r c=git; done; $c push; done")]
    [InlineData("x=ls; for r in 'printf -v x git'; do $r; done; $x push")]
    [InlineData("bash <<EOF\nfor c in git; do \\$c push; done\nEOF")]
    [InlineData("for r in read; do for c in ls; do $r c <<< git; $c push; done; done")]
    [InlineData("for c in ls; do . ./set-c.sh; $c push; done")]
    [InlineData("trap 'c=git' DEBUG; for c in ls; do $c push; done")]
    [InlineData("declare -n c=d; for c in d; do d=git; $c push; done")]
    [InlineData("declare -l c; for c in GIT; do $c push; done")]
    [InlineData("for c in ls; do for c in git; do :; done; $c push; done")]
    [InlineData("f() { for c in git; do :; done; }; for c in ls; do f; $c push; done")]
    [InlineData("f() { c=git; }; for c in ls; do f; $c push; done")]
    [InlineData("for c in ls; do f() { $c push; }; done; c=git; f")]
    [InlineData("for c in ls; do f() { $c push; }; done; for c in git; do f; done")]
    [InlineData("for c in ls git; do :; done; $c push")]
    [InlineData("c=ls; for c in git; do :; done; $c push")]
    [InlineData("c=git; for c in $none; do :; done; $c push")]
    [InlineData("c=git; for c in; do :; done; $c push")]
    // The words are not what the text shows.
    [InlineData("set -- git; for c; do $c push; done")]
    [InlineData("set -- git; for c do $c push; done")]
    [InlineData("set -- git; for c in \"$@\"; do $c push; done")]
    [InlineData("for c in $(echo git); do $c push; done")]
    [InlineData("for c in ls `echo git`; do $c push; done")]
    [InlineData("x=git; for c in $x; do $c push; done")]
    [InlineData("for c in g?t; do $c push; done")]
    [InlineData("for c in 'g?t'; do $c push; done")]
    [InlineData("shopt -s extglob; for c in '@(git)'; do $c push; done")]
    [InlineData("for c in {ls,git}; do $c push; done")]
    [InlineData("for c in ~/git; do $c push; done")]
    [InlineData("IFS=x; for c in gitxpush; do $c; done")]
    [InlineData("for IFS in x; do for c in gitxpush; do $c; done; done")]
    [InlineData("for c in gitxpush; do IFS=x; $c; done")]
    [InlineData("select c in ls; do $c push; break; done <<< git")]
    [InlineData("select c in ls; do $REPLY push; break; done <<< git")]
    [InlineData("for REPLY in ls; do read <<< git; $REPLY push; done")]
    [InlineData("for _ in ls; do : git; $_ push; done")]
    [InlineData("for BASH_REMATCH in ls; do [[ git =~ git ]]; $BASH_REMATCH push; done")]
    [InlineData("for c in ls; do ${c/ls/git} push; done")]
    [InlineData("for c in ls; do ${c:+git} push; done")]
    [InlineData("d=git; for c in d; do ${!c} push; done")]
    [InlineData("for ((c=0; c<1; c++)); do x=git; $x push; done")]
    public void ACommandNamedByALoopVariableIsSeenAsTheProgramThatRuns(string command) => AssertPushIsSeen(command);

    [Theory]
    [InlineData("for t in node npm; do \"$t\" --version; done", "node --version", "npm --version")]
    [InlineData("for t in node npm; do $t --version 2>&1 | head -1; done", "head -1", "node --version", "npm --version")]
    [InlineData("for t in node npm; do if command -v \"$t\" >/dev/null; then \"$t\" --version; fi; done",
        "command -v <\"$t\">", "node --version", "npm --version")]
    [InlineData("for t in \"git log\" ls; do $t -1; done", "git log -1", "ls -1")]
    [InlineData("for d in a b; do for t in x y; do bin/$t \"$d\"; done; done", "bin/x <\"$d\">", "bin/y <\"$d\">")]
    [InlineData("check() { for t in node npm; do $t --version; done; }; check", "check", "node --version", "npm --version")]
    // Each loop has its own words, although both use one name.
    [InlineData("for t in a b; do $t 1; done; for t in c; do $t 2; done", "a 1", "b 1", "c 2")]
    [InlineData("x=node; $x --version", "node --version")]
    [InlineData("x=node\n$x --version", "node --version")]
    [InlineData("a=(x y); unset a[0]; x=node; $x --version", "unset a [0]", "node --version")]
    // A wrapper function whose calls change nothing that the text reads as a command.
    [InlineData("run() { \"$@\"; }; run export A=1; run set -e; for t in node; do $t -v; done", "run export A=1", "export A=1", "run set -e", "set -e", "node -v")]
    [InlineData("bash <<EOF\nfor t in node; do \\$t -v; done\nEOF", "bash", "node -v")]
    public void LiteralWordsOfALoopAreCheckedOneByOne(string command, params string[] expected)
    {
        var analysis = BashCommandAnalysisTests.Analyze(command, []);
        Assert.Empty(analysis.Opaque);
        Assert.Equal(expected.Order(StringComparer.Ordinal), Commands(analysis).Order(StringComparer.Ordinal));
    }

    // Each text is small and asks for much more work than it has characters.
    [Fact]
    public void TheWorkStaysBounded()
    {
        var words = string.Join(' ', Enumerable.Range(0, 60_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.NotEmpty(BashCommandAnalysisTests.Analyze(
            $"for a in {words}; do {string.Concat(Enumerable.Repeat("$a;", 2000))} done", []).Opaque);
        var loops = Enumerable.Range(0, 30).ToArray();
        Assert.NotEmpty(BashCommandAnalysisTests.Analyze(string.Concat(loops.Select(loop => $"for v{loop} in a b; do "))
            + string.Concat(loops.Select(loop => $"$v{loop}")) + string.Concat(loops.Select(_ => "; done")), []).Opaque);
        foreach (var text in new[]
        {
            string.Concat(Enumerable.Repeat("x=1\n", 40_000)),
            string.Concat(Enumerable.Repeat("x=1 ", 40_000)) + ":",
            string.Concat(Enumerable.Repeat("for c in a; do $c; done\n", 4_000)),
            "for c in a; do " + string.Concat(Enumerable.Repeat("$(", 20_000)) + "$c" + new string(')', 20_000) + "; done",
            "for c in a; do " + new string('(', 20_000) + string.Concat(Enumerable.Repeat("$c;", 2_000)) + new string(')', 20_000) + "; done",
            string.Concat(Enumerable.Repeat("for c in a; do ", 5_000)) + "$c" + string.Concat(Enumerable.Repeat("; done", 5_000)),
            "x=" + string.Concat(Enumerable.Repeat("${a:-", 20_000)) + new string('}', 20_000) + "\n$x"
        }) BashCommandAnalysisTests.Analyze(text, []);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), watch.Elapsed.ToString());
    }

    private static void AssertPushIsSeen(string command)
    {
        var analysis = BashCommandAnalysisTests.Analyze(command, []);
        Assert.True(analysis.Opaque.Count > 0 || Commands(analysis).Contains("git push"), string.Join(" | ", Commands(analysis)));
    }
}
