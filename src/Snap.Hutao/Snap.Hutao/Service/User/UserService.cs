// Copyright (c) DGP Studio. All rights reserved.
// Licensed under the MIT license.

using Microsoft.UI.Xaml.Controls;
using Snap.Hutao.Core.Database;
using Snap.Hutao.Core.DependencyInjection.Abstraction;
using Snap.Hutao.Factory.ContentDialog;
using Snap.Hutao.Service.Abstraction;
using Snap.Hutao.UI.Xaml.Data;
using Snap.Hutao.ViewModel.User;
using Snap.Hutao.Web.Hoyolab;
using Snap.Hutao.Web.Hoyolab.Bbs.User;
using Snap.Hutao.Web.Hoyolab.Passport;
using Snap.Hutao.Web.Hoyolab.Takumi.Binding;
using Snap.Hutao.Web.Response;
using BindingUser = Snap.Hutao.ViewModel.User.User;
using EntityUser = Snap.Hutao.Model.Entity.User;

namespace Snap.Hutao.Service.User;

[Service(ServiceLifetime.Singleton, typeof(IUserService))]
internal sealed partial class UserService : IUserService
{
    private readonly IUserInitializationService userInitializationService;
    private readonly IProfilePictureService profilePictureService;
    private readonly IUserCollectionService userCollectionService;
    private readonly IContentDialogFactory contentDialogFactory;
    private readonly IServiceProvider serviceProvider;
    private readonly IUserRepository userRepository;

    [GeneratedConstructor]
    public partial UserService(IServiceProvider serviceProvider);

    public partial ITaskContext TaskContext { get; }

    public ValueTask RemoveUserAsync(BindingUser user)
    {
        return userCollectionService.RemoveUserAsync(user);
    }

    public ValueTask<AdvancedDbCollectionView<BindingUser, EntityUser>> GetUsersAsync()
    {
        return userCollectionService.GetUsersAsync();
    }

    public async ValueTask<ValueResult<UserOptionResultKind, string?>> ProcessInputCookieAsync(InputCookie inputCookie)
    {
        ContentDialog dialog = await contentDialogFactory
            .CreateForIndeterminateProgressAsync(SH.ServiceUserProcessInputCookieDialogTitle)
            .ConfigureAwait(false);

        using (await contentDialogFactory.BlockAsync(dialog).ConfigureAwait(false))
        {
            await TaskContext.SwitchToBackgroundAsync();
            (Cookie cookie, bool isOversea, string? deviceFp) = inputCookie;

            string? mid = cookie.GetAccountMid();

            if (string.IsNullOrEmpty(mid))
            {
                return new(UserOptionResultKind.CookieInvalid, SH.ServiceUserProcessCookieNoMid);
            }

            if (await this.GetUserByMidAsync(mid).ConfigureAwait(false) is not { } user)
            {
                return await userCollectionService.TryCreateAndAddUserFromInputCookieAsync(inputCookie).ConfigureAwait(false);
            }

            if (user.IsOversea != isOversea || !cookie.TryGetSToken(out Cookie? sToken)
                || !string.Equals(user.Entity.Aid, sToken.GetValueOrDefault(Cookie.STUID), StringComparison.Ordinal))
            {
                return new(UserOptionResultKind.CookieInvalid, SH.ServiceUserProcessCookieNoSToken);
            }

            await TaskContext.SwitchToMainThreadAsync();
            (Cookie?, Cookie?, Cookie?, DateTimeOffset) previousCredentials = (user.SToken, user.LToken, user.CookieToken, user.Entity.CookieTokenLastUpdateTime);
            (UserInfo?, IAdvancedCollectionView<UserGameRole>, string?, DateTimeOffset) previousProfile = (user.UserInfo, user.UserGameRoles, user.Entity.Fingerprint, user.Entity.FingerprintLastUpdateTime);
            (bool, bool) previousInitialization = (user.IsInitialized, user.NeedDbUpdateAfterResume);
            bool saved = false;
            try
            {
                user.IsInitialized = false;
                user.SToken = sToken;
                user.LToken = cookie.TryGetLToken(isOversea, out Cookie? lToken) ? lToken : (isOversea ? user.LToken : null);
                user.CookieToken = cookie.TryGetCookieToken(isOversea, out Cookie? cookieToken) ? cookieToken : (isOversea ? user.CookieToken : null);
                if (!isOversea)
                {
                    user.Entity.CookieTokenLastUpdateTime = user.CookieToken is null ? default : DateTimeOffset.UtcNow;
                }

                user.TryUpdateFingerprint(deviceFp);
                await TaskContext.SwitchToBackgroundAsync();
                await userInitializationService.ResumeUserAsync(user).ConfigureAwait(false);
                if (!user.IsInitialized)
                {
                    return new(UserOptionResultKind.CookieInvalid, SH.ServiceUserProcessCookieRequestUserInfoFailed);
                }

                userRepository.UpdateUser(user.Entity);
                user.NeedDbUpdateAfterResume = false;
                saved = true;
                return new(UserOptionResultKind.CookieUpdated, mid);
            }
            finally
            {
                // Preserve the existing account if replacement credentials cannot initialize it.
                if (!saved)
                {
                    await TaskContext.SwitchToMainThreadAsync();
                    (user.SToken, user.LToken, user.CookieToken, user.Entity.CookieTokenLastUpdateTime) = previousCredentials;
                    (user.UserInfo, user.UserGameRoles, user.Entity.Fingerprint, user.Entity.FingerprintLastUpdateTime) = previousProfile;
                    (user.IsInitialized, user.NeedDbUpdateAfterResume) = previousInitialization;
                }
            }
        }
    }

    public async ValueTask<bool> RefreshCookieTokenAsync(EntityUser user)
    {
        string? aid = user.Aid;
        string? mid = user.Mid;
        Cookie? sToken = user.SToken;
        if (string.IsNullOrEmpty(aid) || string.IsNullOrEmpty(mid) || sToken is null)
        {
            return false;
        }

        UidCookieToken? uidCookieToken;
        using (IServiceScope scope = serviceProvider.CreateScope())
        {
            IPassportClient passportClient = scope.ServiceProvider
                .GetRequiredService<IOverseaSupportFactory<IPassportClient>>()
                .Create(user.IsOversea);

            Response<UidCookieToken> cookieTokenResponse = await passportClient
                .GetCookieAccountInfoBySTokenAsync(user)
                .ConfigureAwait(false);

            if (!ResponseValidator.TryValidate(cookieTokenResponse, scope.ServiceProvider, out uidCookieToken))
            {
                return false;
            }
        }

        if (!ReferenceEquals(sToken, user.SToken) || !userRepository.Execute(query => query.Any(u => u.Mid == mid)))
        {
            return false;
        }

        user.CookieToken = Cookie.FromCookieToken(aid, mid, uidCookieToken.CookieToken, user.IsOversea);
        user.CookieTokenLastUpdateTime = DateTimeOffset.UtcNow;
        userRepository.UpdateUser(user);
        return true;
    }

    public async ValueTask RefreshProfilePictureAsync(UserGameRole userGameRole)
    {
        await profilePictureService.RefreshUserGameRoleAsync(userGameRole).ConfigureAwait(false);
    }
}
