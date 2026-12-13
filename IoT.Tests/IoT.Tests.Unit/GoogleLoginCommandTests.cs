using FluentAssertions;
using IoT.Application.Auth.Commands;
using IoT.Application.Common.Interfaces;
using IoT.Domain.Common;
using IoT.Domain.Entities;
using IoT.Domain.Repositories;
using IoT.Infrastructure.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace IoT.Tests.IoT.Tests.Unit;

public sealed class GoogleLoginCommandTests
{
    private static readonly Guid T1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid T2 = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static JwtTokenGenerator CreateJwtGenerator()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:SecretKey"] = "unit-test-secret-key-at-least-32-characters-long!",
                ["Jwt:Issuer"] = "IoT-SaaS-Platform",
                ["Jwt:Audience"] = "IoT-Frontend",
                ["Jwt:ExpirationHours"] = "2",
                ["Jwt:RefreshExpirationDays"] = "14"
            })
            .Build();
        return new JwtTokenGenerator(config);
    }

    [Fact]
    public async Task GoogleTokenValidator_WhenClientIdNotConfigured_FailsClosed()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        var validator = new GoogleTokenValidator(config, NullLogger<GoogleTokenValidator>.Instance);

        var payload = await validator.ValidateAsync("header.payload.signature", CancellationToken.None);

        payload.Should().BeNull();
    }

    [Fact]
    public async Task Handle_InvalidToken_ReturnsInvalidGoogleToken_WithoutWritingAnything()
    {
        var google = new Mock<IGoogleTokenValidator>();
        google.Setup(v => v.ValidateAsync("bad-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync((GoogleTokenPayload?)null);

        var tenants = new Mock<ITenantRepository>();
        var customers = new Mock<ICustomerRepository>();
        var users = new Mock<IUserRepository>();
        var hasher = new Mock<IPasswordHasher>();
        var audit = new Mock<IAuditLogRepository>();
        var uow = new Mock<IUnitOfWork>();

        var handler = new GoogleLoginCommandHandler(
            google.Object,
            tenants.Object,
            customers.Object,
            users.Object,
            hasher.Object,
            CreateJwtGenerator(),
            audit.Object,
            uow.Object,
            NullLogger<GoogleLoginCommandHandler>.Instance);

        var res = await handler.Handle(new GoogleLoginCommand("bad-token"), CancellationToken.None);

        res.IsFailure.Should().BeTrue();
        res.Error.Code.Should().Be("Auth.InvalidGoogleToken");
        users.Verify(r => r.AddAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()), Times.Never);
        uow.Verify(r => r.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_ExistingUserByGoogleSubjectId_SignsInDirectly_WithoutCreatingTenant()
    {
        var tenant = Tenant.CreateWithId(T1, "Hogar Ana", "HOGAR-ANA").Value;
        var root = Customer.Create(T1, "Hogar Ana", null, "ROOT").Value;
        var user = User.Create(T1, "ana@ejemplo.com", "ana@ejemplo.com", "BCRYPT_HASH", "Ana Gómez", "Admin").Value;
        user.AssignToCustomer(root.Id);
        user.LinkGoogleIdentity("google-sub-123").IsSuccess.Should().BeTrue();

        var google = new Mock<IGoogleTokenValidator>();
        google.Setup(v => v.ValidateAsync("valid-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GoogleTokenPayload("google-sub-123", "ana@ejemplo.com", "Ana Gómez"));

        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(r => r.GetByIdAsync(T1, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);

        var customers = new Mock<ICustomerRepository>();
        customers.Setup(r => r.GetByIdAsync(root.Id, It.IsAny<CancellationToken>())).ReturnsAsync(root);

        var users = new Mock<IUserRepository>();
        users.Setup(r => r.FindCandidatesByGoogleSubjectIdGlobalAsync("google-sub-123", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { user });

        var hasher = new Mock<IPasswordHasher>();
        var audit = new Mock<IAuditLogRepository>();
        var uow = new Mock<IUnitOfWork>();

        var handler = new GoogleLoginCommandHandler(
            google.Object,
            tenants.Object,
            customers.Object,
            users.Object,
            hasher.Object,
            CreateJwtGenerator(),
            audit.Object,
            uow.Object,
            NullLogger<GoogleLoginCommandHandler>.Instance);

        var res = await handler.Handle(new GoogleLoginCommand("valid-token"), CancellationToken.None);

        res.IsSuccess.Should().BeTrue();
        res.Value.UserId.Should().Be(user.Id);
        res.Value.TenantId.Should().Be(T1);
        res.Value.Token.Should().NotBeNullOrWhiteSpace();
        res.Value.RefreshToken.Should().NotBeNullOrWhiteSpace();
        tenants.Verify(r => r.AddAsync(It.IsAny<Tenant>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_ExistingInvitedUserByVerifiedEmail_LinksGoogleSubject_AndClearsMustChangePassword()
    {
        var tenant = Tenant.CreateWithId(T1, "Empresa Caribe", "EMP-CARIBE").Value;
        var root = Customer.Create(T1, "Empresa Caribe", null, "ROOT").Value;
        var invitedUser = User.Create(
            T1,
            "operador@caribe.do",
            "operador@caribe.do",
            "TEMP_HASH",
            "Operador Invitado",
            "Operator",
            mustChangePassword: true).Value;
        invitedUser.AssignToCustomer(root.Id);

        var google = new Mock<IGoogleTokenValidator>();
        google.Setup(v => v.ValidateAsync("valid-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GoogleTokenPayload("google-sub-op", "operador@caribe.do", "Operador Invitado"));

        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(r => r.GetByIdAsync(T1, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);

        var customers = new Mock<ICustomerRepository>();
        customers.Setup(r => r.GetByIdAsync(root.Id, It.IsAny<CancellationToken>())).ReturnsAsync(root);

        var users = new Mock<IUserRepository>();
        users.Setup(r => r.FindCandidatesByGoogleSubjectIdGlobalAsync("google-sub-op", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<User>());
        users.Setup(r => r.FindCandidatesByUsernameOrEmailGlobalAsync("operador@caribe.do", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { invitedUser });

        var hasher = new Mock<IPasswordHasher>();
        hasher.Setup(h => h.Hash(It.IsAny<string>())).Returns("ROTATED_RANDOM_HASH");

        var audit = new Mock<IAuditLogRepository>();
        var uow = new Mock<IUnitOfWork>();

        var handler = new GoogleLoginCommandHandler(
            google.Object,
            tenants.Object,
            customers.Object,
            users.Object,
            hasher.Object,
            CreateJwtGenerator(),
            audit.Object,
            uow.Object,
            NullLogger<GoogleLoginCommandHandler>.Instance);

        var res = await handler.Handle(new GoogleLoginCommand("valid-token"), CancellationToken.None);

        res.IsSuccess.Should().BeTrue();
        invitedUser.GoogleSubjectId.Should().Be("google-sub-op");
        invitedUser.MustChangePassword.Should().BeFalse();
        invitedUser.PasswordHash.Should().Be("ROTATED_RANDOM_HASH");
        res.Value.MustChangePassword.Should().BeFalse();
    }

    [Fact]
    public async Task Handle_ExistingUserLinkedToDifferentGoogleSubject_RejectsWithMismatch()
    {
        var tenant = Tenant.CreateWithId(T1, "Hogar Ana", "HOGAR-ANA").Value;
        var root = Customer.Create(T1, "Hogar Ana", null, "ROOT").Value;
        var user = User.Create(T1, "ana@ejemplo.com", "ana@ejemplo.com", "BCRYPT_HASH", "Ana Gómez", "Admin").Value;
        user.AssignToCustomer(root.Id);
        user.LinkGoogleIdentity("original-google-sub");

        var google = new Mock<IGoogleTokenValidator>();
        google.Setup(v => v.ValidateAsync("valid-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GoogleTokenPayload("different-google-sub", "ana@ejemplo.com", "Ana Gómez"));

        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(r => r.GetByIdAsync(T1, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);

        var customers = new Mock<ICustomerRepository>();
        var users = new Mock<IUserRepository>();
        users.Setup(r => r.FindCandidatesByGoogleSubjectIdGlobalAsync("different-google-sub", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<User>());
        users.Setup(r => r.FindCandidatesByUsernameOrEmailGlobalAsync("ana@ejemplo.com", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { user });

        var handler = new GoogleLoginCommandHandler(
            google.Object,
            tenants.Object,
            customers.Object,
            users.Object,
            Mock.Of<IPasswordHasher>(),
            CreateJwtGenerator(),
            Mock.Of<IAuditLogRepository>(),
            Mock.Of<IUnitOfWork>(),
            NullLogger<GoogleLoginCommandHandler>.Instance);

        var res = await handler.Handle(new GoogleLoginCommand("valid-token"), CancellationToken.None);

        res.IsFailure.Should().BeTrue();
        res.Error.Code.Should().Be("Auth.GoogleAccountMismatch");
        user.GoogleSubjectId.Should().Be("original-google-sub");
    }

    [Fact]
    public async Task Handle_BrandNewGoogleUser_CreatesIsolatedTenant_RootCustomer_AndAdminAccount()
    {
        Tenant? createdTenant = null;
        Customer? createdRoot = null;
        User? createdUser = null;

        var google = new Mock<IGoogleTokenValidator>();
        google.Setup(v => v.ValidateAsync("new-google-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GoogleTokenPayload("google-sub-new", "nuevo@gmail.com", "Carlos Pérez"));

        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(r => r.AddAsync(It.IsAny<Tenant>(), It.IsAny<CancellationToken>()))
            .Callback<Tenant, CancellationToken>((t, _) => createdTenant = t);

        var customers = new Mock<ICustomerRepository>();
        customers.Setup(r => r.AddAsync(It.IsAny<Customer>(), It.IsAny<CancellationToken>()))
            .Callback<Customer, CancellationToken>((c, _) => createdRoot = c);

        var users = new Mock<IUserRepository>();
        users.Setup(r => r.FindCandidatesByGoogleSubjectIdGlobalAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<User>());
        users.Setup(r => r.FindCandidatesByUsernameOrEmailGlobalAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<User>());
        users.Setup(r => r.AddAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()))
            .Callback<User, CancellationToken>((u, _) => createdUser = u);

        var hasher = new Mock<IPasswordHasher>();
        hasher.Setup(h => h.Hash(It.IsAny<string>())).Returns("RANDOM_HIGH_ENTROPY_HASH");

        var handler = new GoogleLoginCommandHandler(
            google.Object,
            tenants.Object,
            customers.Object,
            users.Object,
            hasher.Object,
            CreateJwtGenerator(),
            Mock.Of<IAuditLogRepository>(),
            Mock.Of<IUnitOfWork>(),
            NullLogger<GoogleLoginCommandHandler>.Instance);

        var res = await handler.Handle(new GoogleLoginCommand("new-google-token", OrganizationName: "Casa Pérez"), CancellationToken.None);

        res.IsSuccess.Should().BeTrue();
        createdTenant.Should().NotBeNull();
        createdTenant!.Name.Should().Be("Casa Pérez");
        createdRoot.Should().NotBeNull();
        createdRoot!.TenantId.Should().Be(createdTenant.Id);
        createdUser.Should().NotBeNull();
        createdUser!.TenantId.Should().Be(createdTenant.Id);
        createdUser.CustomerId.Should().Be(createdRoot.Id);
        createdUser.Email.Should().Be("nuevo@gmail.com");
        createdUser.GoogleSubjectId.Should().Be("google-sub-new");
        createdUser.RoleName.Should().Be("Admin");
        createdUser.MustChangePassword.Should().BeFalse();
        res.Value.Token.Should().NotBeNullOrWhiteSpace();
        res.Value.RefreshToken.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Handle_MultipleTenantsMatchingEmail_WithoutTenantId_RequiresTenantSelection()
    {
        var u1 = User.Create(T1, "multi@ejemplo.com", "multi@ejemplo.com", "H1", "Multi Uno", "Admin").Value;
        var u2 = User.Create(T2, "multi@ejemplo.com", "multi@ejemplo.com", "H2", "Multi Dos", "Operator").Value;

        var google = new Mock<IGoogleTokenValidator>();
        google.Setup(v => v.ValidateAsync("valid-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GoogleTokenPayload("google-sub-multi", "multi@ejemplo.com", "Multi"));

        var users = new Mock<IUserRepository>();
        users.Setup(r => r.FindCandidatesByGoogleSubjectIdGlobalAsync("google-sub-multi", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<User>());
        users.Setup(r => r.FindCandidatesByUsernameOrEmailGlobalAsync("multi@ejemplo.com", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { u1, u2 });

        var handler = new GoogleLoginCommandHandler(
            google.Object,
            Mock.Of<ITenantRepository>(),
            Mock.Of<ICustomerRepository>(),
            users.Object,
            Mock.Of<IPasswordHasher>(),
            CreateJwtGenerator(),
            Mock.Of<IAuditLogRepository>(),
            Mock.Of<IUnitOfWork>(),
            NullLogger<GoogleLoginCommandHandler>.Instance);

        var res = await handler.Handle(new GoogleLoginCommand("valid-token"), CancellationToken.None);

        res.IsFailure.Should().BeTrue();
        res.Error.Code.Should().Be("Auth.TenantRequired");
    }

    [Fact]
    public async Task Handle_BrandNewUser_WithExplicitForeignTenantId_RejectsInsteadOfCreatingTenant()
    {
        var google = new Mock<IGoogleTokenValidator>();
        google.Setup(v => v.ValidateAsync("valid-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GoogleTokenPayload("google-sub-999", "intruso@ejemplo.com", "Intruso"));

        var users = new Mock<IUserRepository>();
        users.Setup(r => r.GetByGoogleSubjectIdAsync(T1, "google-sub-999", It.IsAny<CancellationToken>()))
            .ReturnsAsync((User?)null);
        users.Setup(r => r.GetByEmailAsync(T1, "intruso@ejemplo.com", It.IsAny<CancellationToken>()))
            .ReturnsAsync((User?)null);

        var tenants = new Mock<ITenantRepository>();

        var handler = new GoogleLoginCommandHandler(
            google.Object,
            tenants.Object,
            Mock.Of<ICustomerRepository>(),
            users.Object,
            Mock.Of<IPasswordHasher>(),
            CreateJwtGenerator(),
            Mock.Of<IAuditLogRepository>(),
            Mock.Of<IUnitOfWork>(),
            NullLogger<GoogleLoginCommandHandler>.Instance);

        var res = await handler.Handle(new GoogleLoginCommand("valid-token", TenantId: T1), CancellationToken.None);

        res.IsFailure.Should().BeTrue();
        res.Error.Code.Should().Be("Auth.InvalidCredentials");
        tenants.Verify(r => r.AddAsync(It.IsAny<Tenant>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_LockedOutUser_ReturnsLockedOutError()
    {
        var tenant = Tenant.CreateWithId(T1, "Hogar Ana", "HOGAR-ANA").Value;
        var root = Customer.Create(T1, "Hogar Ana", null, "ROOT").Value;
        var user = User.Create(T1, "ana@ejemplo.com", "ana@ejemplo.com", "HASH", "Ana", "Admin").Value;
        user.AssignToCustomer(root.Id);
        user.LinkGoogleIdentity("google-sub-locked");
        for (int i = 0; i < 5; i++) user.RecordFailedLogin();

        var google = new Mock<IGoogleTokenValidator>();
        google.Setup(v => v.ValidateAsync("valid-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GoogleTokenPayload("google-sub-locked", "ana@ejemplo.com", "Ana"));

        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(r => r.GetByIdAsync(T1, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);

        var users = new Mock<IUserRepository>();
        users.Setup(r => r.FindCandidatesByGoogleSubjectIdGlobalAsync("google-sub-locked", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { user });

        var handler = new GoogleLoginCommandHandler(
            google.Object,
            tenants.Object,
            Mock.Of<ICustomerRepository>(),
            users.Object,
            Mock.Of<IPasswordHasher>(),
            CreateJwtGenerator(),
            Mock.Of<IAuditLogRepository>(),
            Mock.Of<IUnitOfWork>(),
            NullLogger<GoogleLoginCommandHandler>.Instance);

        var res = await handler.Handle(new GoogleLoginCommand("valid-token"), CancellationToken.None);

        res.IsFailure.Should().BeTrue();
        res.Error.Code.Should().Be("Auth.LockedOut");
    }
}
