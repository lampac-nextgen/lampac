using System.Collections.Generic;
using Shared.Models.Module;

namespace OidcAuth.Models;

public class OidcAuthConf : ModuleBaseConf
{
    public bool enable { get; set; }

    public bool overrideDeny { get; set; } = true;

    public string name { get; set; } = "OIDC";

    public string authority { get; set; } = "";

    public string publicUrl { get; set; } = "";

    public string clientId { get; set; } = "";

    public string clientSecret { get; set; } = "";

    public string clientAuthMethod { get; set; } = "auto";

    public string scopes { get; set; } = "openid profile email";

    public bool verifyIdTokenSignature { get; set; } = false;

    public bool bindExistingUid { get; set; } = true;

    public bool allowDeviceApprove { get; set; } = true;

    public int defaultGroup { get; set; }

    public int defaultExpiresDays { get; set; }

    public bool unlinkedLog { get; set; } = true;

    public OidcAdminConf admin { get; set; } = new();
}

public class OidcAdminConf
{
    public bool enable { get; set; }

    public bool disablePasswordLogin { get; set; }

    public string cookieName { get; set; } = "oidc_admin";

    public int sessionHours { get; set; } = 24;

    public string groupsClaim { get; set; } = "groups";

    public string scopes { get; set; } = "";

    public List<string> allowedGroups { get; set; } = new();

    public List<string> allowedEmails { get; set; } = new();

    public List<string> allowedSubjects { get; set; } = new();

    public List<string> allowedDomains { get; set; } = new();

    public bool requireVerifiedEmail { get; set; } = true;
}
