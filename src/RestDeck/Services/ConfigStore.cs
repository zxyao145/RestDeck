namespace RestDeck.Services;

public sealed record RepoConfig(string Id, string Type, string Uri, string Password, string AccessKeyId = "", string SecretAccessKey = "", string SshKeyPath = "");
