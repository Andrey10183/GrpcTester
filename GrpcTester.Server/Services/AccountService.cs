using Google.Protobuf.WellKnownTypes;
using Grpc.Core;

namespace GrpcTester.Server.Services;

public sealed class AccountService : GrpcTester.Server.AccountService.AccountServiceBase
{
    private static readonly Lock AccountsLock = new();
    private static readonly List<Account> Accounts =
    [
        NewAccount("acct-1001", "Alex Morgan", "alex@example.test", true, "reader", "editor"),
        NewAccount("acct-1002", "Sam Taylor", "sam@example.test", true, "reader"),
        NewAccount("acct-1003", "Jordan Lee", "jordan@example.test", false, "admin")
    ];

    private static Account NewAccount(string id, string name, string email, bool active, params string[] roles)
    {
        var account = new Account { Id = id, DisplayName = name, Email = email, Active = active, CreatedAt = Timestamp.FromDateTime(DateTime.UtcNow.AddDays(-30)) };
        account.Roles.AddRange(roles);
        return account;
    }

    public override Task<GetAccountResponse> GetAccount(GetAccountRequest request, ServerCallContext context)
    {
        lock (AccountsLock)
        {
            var account = Accounts.FirstOrDefault(a => a.Id.Equals(request.Id, StringComparison.OrdinalIgnoreCase));
            if (account is null) throw new RpcException(new Status(StatusCode.NotFound, $"Account '{request.Id}' was not found."));
            return Task.FromResult(new GetAccountResponse { Account = account.Clone() });
        }
    }

    public override Task<SearchAccountsResponse> SearchAccounts(SearchAccountsRequest request, ServerCallContext context)
    {
        var limit = request.Limit <= 0 ? 50 : Math.Min(request.Limit, 100);
        lock (AccountsLock)
        {
            var matches = Accounts.Where(a => (!request.ActiveOnly || a.Active) &&
                (string.IsNullOrWhiteSpace(request.Query) || a.DisplayName.Contains(request.Query, StringComparison.OrdinalIgnoreCase) || a.Email.Contains(request.Query, StringComparison.OrdinalIgnoreCase))).ToList();
            return Task.FromResult(new SearchAccountsResponse { Matched = matches.Count, Accounts = { matches.Take(limit).Select(a => a.Clone()) } });
        }
    }

    public override Task<UpdateAccountResponse> UpdateAccount(UpdateAccountRequest request, ServerCallContext context)
    {
        lock (AccountsLock)
        {
            var account = Accounts.FirstOrDefault(a => a.Id.Equals(request.Id, StringComparison.OrdinalIgnoreCase));
            if (account is null) throw new RpcException(new Status(StatusCode.NotFound, $"Account '{request.Id}' was not found."));
            account.DisplayName = request.DisplayName;
            account.Email = request.Email;
            account.Active = request.Active;
            return Task.FromResult(new UpdateAccountResponse { Account = account.Clone(), Updated = true, Message = "Account updated" });
        }
    }
}
