using Microsoft.AspNetCore.Authorization;

namespace SolarOps.Api.Infrastructure.Identity;

/// <summary>
/// Authorization policies of the API (#136). Every endpoint either opts out with <c>AllowAnonymous</c> or requires
/// one of these policies; the role sets are the source of truth for the role × endpoint matrix in
/// <c>docs/security/authorization.md</c>. Modules must not spell out role names on endpoints.
/// </summary>
public static class AuthorizationPolicies
{
    /// <summary>Administration: users, roles, the last administrator guard.</summary>
    public const string AdminOnly = "AdminOnly";

    public const string CustomersRead = "CustomersRead";
    public const string CustomersWrite = "CustomersWrite";

    /// <summary>Panel, inverter and labor catalog (#73).</summary>
    public const string CatalogRead = "CatalogRead";
    public const string CatalogWrite = "CatalogWrite";

    public const string QuotesRead = "QuotesRead";
    public const string QuotesWrite = "QuotesWrite";

    public const string ContractsRead = "ContractsRead";
    public const string ContractsWrite = "ContractsWrite";

    /// <summary>Technical PV design (#76 to #78); write is the BPMN lane Projektant.</summary>
    public const string DesignsRead = "DesignsRead";
    public const string DesignsWrite = "DesignsWrite";

    /// <summary>Deciding whether a design suits (BPMN lane Obchod, ADR #207: Sales approves and sends back) (#78).</summary>
    public const string DesignsApprove = "DesignsApprove";

    public const string InstallationsRead = "InstallationsRead";

    /// <summary>Planning an installation: create, edit, schedule (BPMN lane Obchod/Operátor).</summary>
    public const string InstallationsPlan = "InstallationsPlan";

    /// <summary>Field work: state transitions, devices and serial numbers.</summary>
    public const string InstallationsField = "InstallationsField";

    public const string ConnectionRequestsRead = "ConnectionRequestsRead";
    public const string ConnectionRequestsWrite = "ConnectionRequestsWrite";

    /// <summary>Submitting to the distributor, reviewing its conditions, submitting the signed contract (BPMN lane Projektant, #86).</summary>
    public const string ConnectionRequestsSubmit = "ConnectionRequestsSubmit";

    /// <summary>Back-office steps: resubmit, send the contract, record the customer signature (lane Obchod/Operátor; ADR #207 gives Sales T and Designer RWT).</summary>
    public const string ConnectionRequestsProcess = "ConnectionRequestsProcess";

    /// <summary>The simulated distributor is operated by the back office or an admin (BPMN lane Distribučka is an external party, #87).</summary>
    public const string ConnectionRequestsSimulate = "ConnectionRequestsSimulate";

    /// <summary>Production overviews and export from telemetry (#28; ADR #207 row "Alerty, telemetria": R for all, customer own).</summary>
    public const string ProductionRead = "ProductionRead";

    /// <summary>Running the ML prediction and detection of an installation (#376); calls an external service, so back office only.</summary>
    public const string ProductionAnalyze = "ProductionAnalyze";

    /// <summary>Service tickets (#35); a customer sees only its own tickets and only public comments.</summary>
    public const string TicketsRead = "TicketsRead";

    /// <summary>Reporting a fault: the customer for its own installation (ADR #207: "W nahlásenie poruchy"), staff manually.</summary>
    public const string TicketsCreate = "TicketsCreate";

    /// <summary>Triage and state transitions of a ticket (BPMN lane Obchod/Operátor, ADR #207: Operator RWT).</summary>
    public const string TicketsManage = "TicketsManage";

    /// <summary>Internal and public comments on a ticket (#123).</summary>
    public const string TicketsComment = "TicketsComment";

    /// <summary>
    /// Technician field work on tickets (#36, #37): own calendar, start, protocol, material, device replacement, verification.
    /// A technician acts only on visits and tickets assigned to them (404 otherwise); Admin and Operator act on any.
    /// </summary>
    public const string TicketsField = "TicketsField";

    /// <summary>The customer confirms a closed ticket or reopens it within 7 days (#129); only its own tickets (scope).</summary>
    public const string TicketsConfirm = "TicketsConfirm";

    /// <summary>Dashboard summary for staff; the quote part is limited to <see cref="QuotesRead"/> roles in the response.</summary>
    public const string DashboardRead = "DashboardRead";

    /// <summary>
    /// Global search box: every authenticated role may call it, but each result group is limited to what the role may read
    /// (<see cref="CustomersRead"/>, <see cref="QuotesRead"/>, <see cref="InstallationsRead"/>, <see cref="TicketsRead"/>) and to own data for a customer.
    /// </summary>
    public const string SearchRead = "SearchRead";

    /// <summary>
    /// Notification list for the bell: every authenticated role may call it; each item is limited by the module's own
    /// rules (staff queues by role, technician visits and customer tickets and requests by ownership).
    /// </summary>
    public const string NotificationsRead = "NotificationsRead";

    /// <summary>
    /// Chat with the AI assistant: every authenticated role may call it. The assistant reads data only through tools that
    /// require the policy of the matching endpoint and the customer scope, so it never shows more than the role may read.
    /// </summary>
    public const string AssistantUse = "AssistantUse";

    /// <summary>
    /// Policy name → roles allowed by the policy. Read policies include every role that may see the data;
    /// a customer still gets only its own records through <c>ICustomerScope</c> (#137).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> Matrix =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            [AdminOnly] = [Roles.Admin],

            [CustomersRead] = [Roles.Admin, Roles.Sales, Roles.Designer, Roles.Technician, Roles.Operator],
            [CustomersWrite] = [Roles.Admin, Roles.Sales],

            [CatalogRead] = [Roles.Admin, Roles.Sales, Roles.Designer, Roles.Operator],
            [CatalogWrite] = [Roles.Admin, Roles.Sales],

            [QuotesRead] = [Roles.Admin, Roles.Sales, Roles.Designer, Roles.Operator],
            [QuotesWrite] = [Roles.Admin, Roles.Sales],

            [ContractsRead] = [Roles.Admin, Roles.Sales, Roles.Designer, Roles.Operator],
            [ContractsWrite] = [Roles.Admin, Roles.Sales],

            [DesignsRead] = [Roles.Admin, Roles.Sales, Roles.Designer],
            [DesignsWrite] = [Roles.Admin, Roles.Designer],
            [DesignsApprove] = [Roles.Admin, Roles.Sales],

            [InstallationsRead] = [Roles.Admin, Roles.Operator, Roles.Sales, Roles.Designer, Roles.Technician, Roles.Customer],
            [InstallationsPlan] = [Roles.Admin, Roles.Operator, Roles.Sales, Roles.Designer],
            [InstallationsField] = [Roles.Admin, Roles.Operator, Roles.Designer, Roles.Technician],

            [ConnectionRequestsRead] = [Roles.Admin, Roles.Operator, Roles.Sales, Roles.Designer, Roles.Technician, Roles.Customer],
            [ConnectionRequestsWrite] = [Roles.Admin, Roles.Operator, Roles.Sales],
            [ConnectionRequestsSubmit] = [Roles.Admin, Roles.Designer],
            [ConnectionRequestsProcess] = [Roles.Admin, Roles.Operator, Roles.Sales, Roles.Designer],
            [ConnectionRequestsSimulate] = [Roles.Admin, Roles.Operator],

            [ProductionRead] = [Roles.Admin, Roles.Operator, Roles.Sales, Roles.Designer, Roles.Technician, Roles.Customer],
            [ProductionAnalyze] = [Roles.Admin, Roles.Operator],
            [TicketsRead] = [Roles.Admin, Roles.Operator, Roles.Sales, Roles.Designer, Roles.Technician, Roles.Customer],
            [TicketsCreate] = [Roles.Admin, Roles.Operator, Roles.Technician, Roles.Customer],
            [TicketsManage] = [Roles.Admin, Roles.Operator],
            [TicketsComment] = [Roles.Admin, Roles.Operator, Roles.Technician],
            [TicketsField] = [Roles.Admin, Roles.Operator, Roles.Technician],
            [TicketsConfirm] = [Roles.Customer],

            [DashboardRead] = [Roles.Admin, Roles.Sales, Roles.Designer, Roles.Operator, Roles.Technician],

            [SearchRead] = [Roles.Admin, Roles.Sales, Roles.Designer, Roles.Technician, Roles.Operator, Roles.Customer],

            [NotificationsRead] = [Roles.Admin, Roles.Sales, Roles.Designer, Roles.Technician, Roles.Operator, Roles.Customer],

            [AssistantUse] = [Roles.Admin, Roles.Sales, Roles.Designer, Roles.Technician, Roles.Operator, Roles.Customer],
        };

    /// <summary>Names of all policies; used by tests to prove that every policy is documented and exercised.</summary>
    public static readonly IReadOnlyCollection<string> All = Matrix.Keys.ToArray();

    /// <summary>
    /// Registers the policies. There is deliberately no fallback policy: it would also answer unmatched routes,
    /// which must stay 404. Endpoints are protected by explicit policies and the endpoint tests fail when a new
    /// endpoint forgets one (#136).
    /// </summary>
    public static void Configure(AuthorizationOptions options)
    {
        foreach (var (name, roles) in Matrix)
        {
            options.AddPolicy(name, policy => policy.RequireRole(roles));
        }
    }
}
