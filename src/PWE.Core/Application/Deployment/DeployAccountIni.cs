using System.Security.Cryptography;
using System.Text;

namespace PWE.Core.Application.Deployment;

/// <summary>One host section of account.ini. <see cref="Password"/> is the plain text the user wrote (null when empty).</summary>
public sealed record DeployIniEntry(string Host, string UserName, string? Password, string? Label, int Line);

/// <summary>Parsed account.ini. Problems name lines and keys only, never values.</summary>
public sealed record DeployIniParse(IReadOnlyList<DeployIniEntry> Entries, IReadOnlyList<string> Problems);

/// <summary>
/// account.ini: per-host accounts the user keeps in plain text by choice (ADR-016 amendment, 2026-12-02). Layout:
/// <code>
/// ; comment (# also)
/// [192.168.0.10]
/// user=.\admin
/// password=...
/// label=시험장 1
/// </code>
/// Values are trimmed; wrap a value in double quotes to keep leading or trailing spaces. There are no inline comments, so
/// ';' and '#' may appear inside a password. A bad section is skipped and reported by line number.
/// </summary>
public static class DeployAccountIni
{
    public const string FileName = "account.ini";
    public const int SizeLimit = 256 * 1024;
    public const int EntryLimit = DeploymentStoreRules.TargetLimit;

    public static DeployIniParse Parse(string text)
    {
        var entries = new List<DeployIniEntry>();
        var problems = new List<string>();
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Section? section = null;
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            int number = i + 1;
            var line = lines[i].Trim();
            if (i == 0) line = line.TrimStart('﻿');
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line[0] == '[')
            {
                Finish();
                if (!line.EndsWith(']')) { problems.Add($"{number}행: 섹션 이름은 [IP 또는 호스트] 형식입니다."); section = Section.Skipped; continue; }
                var host = DeploymentRules.ValidateHost(line[1..^1]);
                if (!host.IsSuccess) { problems.Add($"{number}행: [{line[1..^1].Trim()}]은(는) IP 주소나 호스트 이름이 아닙니다."); section = Section.Skipped; continue; }
                if (!hosts.Add(host.Value!)) { problems.Add($"{number}행: [{host.Value}]이(가) 두 번 있습니다. 뒤의 것은 쓰지 않습니다."); section = Section.Skipped; continue; }
                section = new Section(host.Value!, number);
                continue;
            }
            int equals = line.IndexOf('=');
            if (section is null) { problems.Add($"{number}행: [IP] 섹션 밖에 있는 줄입니다."); continue; }
            if (equals <= 0) { problems.Add($"{number}행: '키=값' 형식이 아닙니다."); continue; }
            if (section.IsSkipped) continue;
            var key = line[..equals].Trim().ToLowerInvariant();
            var value = Unquote(line[(equals + 1)..].Trim());
            switch (key)
            {
                case "user" or "username": section.User = value; break;
                case "password" or "pwd": section.Password = value; break;
                case "label" or "name": section.Label = value; break;
                default: problems.Add($"{number}행: 알 수 없는 키 '{key}'는 무시합니다(user, password, label)."); break;
            }
        }
        Finish();
        if (entries.Count > EntryLimit)
        {
            problems.Add($"account.ini 항목은 {EntryLimit}개까지 읽습니다.");
            entries.RemoveRange(EntryLimit, entries.Count - EntryLimit);
        }
        return new(entries, problems);

        void Finish()
        {
            if (section is null || section.IsSkipped) return;
            if (string.IsNullOrEmpty(section.User)) problems.Add($"{section.Line}행 [{section.Host}]: user가 없습니다.");
            else if (!DeploymentStoreRules.IsUserName(section.User)) problems.Add($"{section.Line}행 [{section.Host}]: user는 'user', '.\\user', 'PC\\user', 'user@domain' 형식입니다.");
            else if (section.Label is { Length: > DeploymentStoreRules.NameLimit }) problems.Add($"{section.Line}행 [{section.Host}]: label은 {DeploymentStoreRules.NameLimit}자까지입니다.");
            else entries.Add(new(section.Host, section.User, string.IsNullOrEmpty(section.Password) ? null : section.Password,
                string.IsNullOrWhiteSpace(section.Label) ? null : section.Label, section.Line));
            section = null;
        }
    }

    /// <summary>Stable account id for a host's account.ini entry, so targets and run-time lookups agree across reads.</summary>
    public static Guid AccountIdFor(string host)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("pwe-account-ini:" + host.ToLowerInvariant()));
        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>Starting text for a new account.ini: comments and a commented-out example, no secrets.</summary>
    public const string Template =
        "; account.ini — 배포 대상 PC별 계정 (ProjectWorkspaceExplorer)\r\n" +
        "; 이 파일의 비밀번호는 평문입니다. 이 폴더는 현재 Windows 사용자만 읽을 수 있게 두세요.\r\n" +
        "; 대상의 계정이 '(account.ini 또는 현재 로그온)'일 때 같은 IP·호스트 이름의 섹션을 씁니다.\r\n" +
        "; 값 앞뒤 공백을 지키려면 큰따옴표로 감쌉니다. 줄 중간 주석은 없습니다(; # 도 비밀번호에 쓸 수 있음).\r\n" +
        ";\r\n" +
        "; [192.168.0.10]\r\n" +
        "; user=.\\deployuser\r\n" +
        "; password=여기에_비밀번호\r\n" +
        "; label=시험장 1\r\n";

    private static string Unquote(string value) => value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;

    private sealed class Section(string host, int line)
    {
        public static Section Skipped { get; } = new("", 0) { IsSkipped = true };
        public string Host { get; } = host;
        public int Line { get; } = line;
        public bool IsSkipped { get; private init; }
        public string? User { get; set; }
        public string? Password { get; set; }
        public string? Label { get; set; }
    }
}
