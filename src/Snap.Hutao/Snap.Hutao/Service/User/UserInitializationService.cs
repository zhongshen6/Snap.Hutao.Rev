// Copyright (c) DGP Studio. All rights reserved.
// Licensed under the MIT license.

using Snap.Hutao.Core.DependencyInjection.Abstraction;
using Snap.Hutao.Model.Entity.Extension;
using Snap.Hutao.UI.Xaml.Data;
using Snap.Hutao.Web.Hoyolab;
using Snap.Hutao.Web.Hoyolab.Bbs.User;
using Snap.Hutao.Web.Hoyolab.Passport;
using Snap.Hutao.Web.Hoyolab.Takumi.Binding;
using Snap.Hutao.Web.Response;

namespace Snap.Hutao.Service.User;

[Service(ServiceLifetime.Singleton, typeof(IUserInitializationService))]
internal sealed partial class UserInitializationService : IUserInitializationService
{
    private readonly IUserFingerprintService userFingerprintService;
    private readonly IProfilePictureService profilePictureService;
    private readonly IServiceProvider serviceProvider;
    private readonly ITaskContext taskContext;

    [GeneratedConstructor]
    public partial UserInitializationService(IServiceProvider serviceProvider);

    public ValueTask<ViewModel.User.User> ResumeUserAsync(Model.Entity.User entity, CancellationToken token = default)
    {
        ViewModel.User.User user = ViewModel.User.User.From(entity, serviceProvider);
        return ResumeUserAsync(user, token);
    }

    public async ValueTask<ViewModel.User.User> ResumeUserAsync(ViewModel.User.User user, CancellationToken token = default)
    {
        if (!await InitializeUserAsync(user, token).ConfigureAwait(false))
        {
            user.UserInfo = new()
            {
                Uid = SH.ModelBindingUserInitializationFailed,
                Nickname = SH.ModelBindingUserInitializationFailed,
            };

            await taskContext.SwitchToMainThreadAsync();
            user.UserGameRoles = new AdvancedCollectionView<UserGameRole>([]);
        }

        return user;
    }

    public async ValueTask<ViewModel.User.User?> CreateUserFromInputCookieOrDefaultAsync(InputCookie inputCookie, CancellationToken token = default)
    {
        // 这里只负责创建实体用户，稍后在用户服务中保存到数据库
        (Cookie cookie, bool isOversea, string? deviceFp) = inputCookie;
        Model.Entity.User entity = Model.Entity.User.From(cookie, isOversea);
        entity.TryUpdateFingerprint(deviceFp);

        if (entity.Aid is not null && entity.Mid is not null)
        {
            ViewModel.User.User user = ViewModel.User.User.From(entity, serviceProvider);
            bool initialized = await InitializeUserAsync(user, token).ConfigureAwait(false);

            return initialized ? user : null;
        }

        return null;
    }

    private static async ValueTask<bool> TryRefreshCredentialsAsync(IServiceProvider serviceProvider, ViewModel.User.User user, CancellationToken token)
    {
        bool isOversea = user.IsOversea;
        Cookie? lToken = user.LToken;
        Cookie? cookieToken = user.CookieToken;
        bool refreshLToken = lToken is null || (!isOversea && !lToken.TryGetLToken(false, out _));
        bool refreshCookieToken = cookieToken is null || (!isOversea && !cookieToken.TryGetCookieToken(false, out _))
            || user.Entity.CookieTokenLastUpdateTime <= DateTimeOffset.UtcNow - TimeSpan.FromDays(1);
        if (!refreshLToken && !refreshCookieToken)
        {
            return true;
        }

        string? accountId = user.Entity.Aid;
        string? mid = user.Entity.Mid;
        if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(mid))
        {
            return false;
        }

        IPassportClient passportClient = serviceProvider
            .GetRequiredService<IOverseaSupportFactory<IPassportClient>>()
            .Create(isOversea);

        if (refreshLToken)
        {
            Response<LTokenWrapper> response = await passportClient.GetLTokenBySTokenAsync(user.Entity, token).ConfigureAwait(false);
            if (!ResponseValidator.TryValidate(response, serviceProvider, out LTokenWrapper? result))
            {
                return false;
            }

            lToken = Cookie.FromLToken(accountId, mid, result.LToken, isOversea);
        }

        DateTimeOffset? refreshedAt = null;
        if (refreshCookieToken)
        {
            Response<UidCookieToken> response = await passportClient.GetCookieAccountInfoBySTokenAsync(user.Entity, token).ConfigureAwait(false);
            if (!ResponseValidator.TryValidate(response, serviceProvider, out UidCookieToken? result))
            {
                return false;
            }

            cookieToken = Cookie.FromCookieToken(accountId, mid, result.CookieToken, isOversea);
            refreshedAt = DateTimeOffset.UtcNow;
        }

        // Commit both credentials together so a failed exchange cannot replace half the pair.
        token.ThrowIfCancellationRequested();
        user.LToken = lToken;
        user.CookieToken = cookieToken;
        if (refreshedAt is { } timestamp)
        {
            user.Entity.CookieTokenLastUpdateTime = timestamp;
        }

        user.NeedDbUpdateAfterResume = true;
        return true;
    }

    private static async ValueTask<bool> TrySetUserUserInfoAsync(IServiceProvider serviceProvider, ViewModel.User.User user, CancellationToken token)
    {
        IUserClient userClient = serviceProvider
            .GetRequiredService<IOverseaSupportFactory<IUserClient>>()
            .Create(user.IsOversea);

        Response<UserFullInfoWrapper> response = await userClient
            .GetUserFullInfoAsync(user.Entity, token)
            .ConfigureAwait(false);

        if (ResponseValidator.TryValidate(response, serviceProvider, out UserFullInfoWrapper? wrapper))
        {
            user.UserInfo = wrapper.UserInfo;
            return true;
        }

        return false;
    }

    private async ValueTask<bool> TrySetUserUserGameRolesAsync(IServiceProvider serviceProvider, ViewModel.User.User user, CancellationToken token)
    {
        BindingClient bindingClient = serviceProvider.GetRequiredService<BindingClient>();

        Response<ListWrapper<UserGameRole>> userGameRolesResponse = await bindingClient
            .GetUserGameRolesOverseaAwareAsync(user.Entity, token)
            .ConfigureAwait(false);

        if (ResponseValidator.TryValidate(userGameRolesResponse, serviceProvider, out ListWrapper<UserGameRole>? wrapper))
        {
            // Replacing the bound collection attaches UI-facing CurrentChanged handlers.
            await taskContext.SwitchToMainThreadAsync();
            user.UserGameRoles = wrapper.List.AsAdvancedCollectionView();
            return true;
        }

        return false;
    }

    private async ValueTask<bool> InitializeUserAsync(ViewModel.User.User user, CancellationToken token = default)
    {
        if (user.IsInitialized)
        {
            // Prevent multiple initialization.
            return true;
        }

        if (user.SToken is null)
        {
            return false;
        }

        using (IServiceScope scope = serviceProvider.CreateScope())
        {
            IServiceProvider serviceProvider = scope.ServiceProvider;

            if (!await TryRefreshCredentialsAsync(serviceProvider, user, token).ConfigureAwait(false))
            {
                return false;
            }

            if (!await TrySetUserUserInfoAsync(serviceProvider, user, token).ConfigureAwait(false))
            {
                return false;
            }

            if (!await TrySetUserUserGameRolesAsync(serviceProvider, user, token).ConfigureAwait(false))
            {
                return false;
            }
        }

        await userFingerprintService.TryInitializeAsync(user, token).ConfigureAwait(false);
        await profilePictureService.TryInitializeAsync(user, token).ConfigureAwait(false);

        return user.IsInitialized = true;
    }
}
