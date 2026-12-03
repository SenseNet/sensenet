using System;

namespace SenseNet.ContentRepository.Storage.DataModel
{
    /// <summary>Stored properties of a configured admin page user for server-side authentication.</summary>
    public sealed class AdminPageUserData(int nodeId, string path, bool enabled, string domain, string fullName,
        string passwordHash, string loginName, DateTime creationDate = default, string email = null)
    {
        public int NodeId { get; } = nodeId;
        public string Path { get; } = path;
        public DateTime CreationDate { get; } = creationDate;
        public bool Enabled { get; } = enabled;
        public string Domain { get; } = domain;
        public string FullName { get; } = fullName;
        public string PasswordHash { get; } = passwordHash;
        public string LoginName { get; } = loginName;
        public string Email { get; } = email;
    }
}
