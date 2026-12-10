using SenseNet.ContentRepository.Storage.Security;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SenseNet.AdminPages
{
    internal class AdminPageUser : IUser
    {
        public bool Enabled { get => true; set { return; }}

        public string Domain { get; set; }

        public string Email { get; set; }
        public string FullName { get; set; }
        public string Password { set => throw new NotImplementedException(); }
        public string PasswordHash { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }

        public string Username { get; set; }

        public bool IsOperator => false;

        public DateTime LastLoggedOut { get; set; }
        public MembershipExtension MembershipExtension { get; set; }

        public string Path { get; init; }

        public string? AuthenticationType => "Portal";

        public bool IsAuthenticated { get; set; }

        public string? Name { get; set; }

        public int Id { get; set; }

        public IEnumerable<int> GetDynamicGroups(int entityId) => Array.Empty<int>();

        public bool IsInContainer(ISecurityContainer container) => false;

        public bool IsInGroup(IGroup group) => false;

        public bool IsInGroup(int securityGroupId) => false;

        public bool IsInOrganizationalUnit(IOrganizationalUnit orgUnit) => false;
    }
}
