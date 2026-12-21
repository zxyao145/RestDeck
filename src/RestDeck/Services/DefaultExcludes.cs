using System.Collections.Generic;

namespace RestDeck.Services;

/// <summary>Global exclude rules a fresh install starts with (see <see cref="FileConfigStore.LoadConfig"/>); editable like any others.</summary>
public static class DefaultExcludes
{
    public static IReadOnlyList<string> Lines { get; } = ResticCli.SplitLines(
        """
        # =========================
        # 通用操作系统垃圾文件
        # =========================
        *.log
        *.tmp
        *.swp
        *.DS_Store
        Thumbs.db
        # =========================
        # Java / Maven / Gradle
        # =========================
        target/
        build/
        out/
        .gradle/
        .mvn/
        *.class
        *.jar
        *.war
        *.ear
        # =========================
        # C# / .NET / Visual Studio
        # =========================
        bin/
        obj/
        [Bb]uild/
        [Bb]uilds/
        *.dll
        *.pdb
        *.exe
        *.user
        *.suo
        *.cache
        *.vs/
        release/
        releases/
        Release/
        Releases/
        # =========================
        # Node.js / npm / Yarn / pnpm
        # =========================
        node_modules/
        npm-debug.log*
        yarn-debug.log*
        yarn-error.log*
        .pnpm-store/
        .pnpm-debug.log*
        # =========================
        # Next.js / React / 前端框架产物
        # =========================
        .next/
        .turbo/
        dist/
        .cache/
        # =========================
        # 测试 / 临时文件
        # =========================
        coverage/
        .vscode/
        .idea/
        *.iml
        **/.history
        .scratch
        .claude/worktrees
        .worktree
        .codegraph
        # =========================
        # 移动端 / Python 依赖
        # =========================
        Pods
        .venv
        """);
}
