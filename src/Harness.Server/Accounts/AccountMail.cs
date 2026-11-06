using System.Threading.Channels;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Npgsql;
using NpgsqlTypes;

internal sealed record AccountMailSettingsView(bool Configured, string? Host, int? Port, string? Username, bool HasPassword, string? FromAddress);

internal abstract record AccountMailMessage(string To, string Capability);
internal sealed record PasswordResetMail(string To, string Capability) : AccountMailMessage(To, Capability);
internal sealed record EmailVerificationMail(string To, string Capability) : AccountMailMessage(To, Capability);

/// <summary>
/// Optional administrator-configured SMTP for account recovery, through an external service with verified
/// TLS. Messages go through a bounded queue so a public response never waits on delivery. Without settings
/// the self-service forgot-password feature is simply absent.
/// </summary>
internal sealed class AccountMailService(
    IConfiguration configuration, CredentialProtector protector, AccountLinks links, ILogger<AccountMailService> logger) : BackgroundService
{
    private const string PasswordContext = "harness:account-mail-password:v1";
    internal const int MaximumPasswordBytes = 4096;
    private string _connectionString => ConfigurationValue.Required(
        configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
    private readonly Channel<AccountMailMessage> _queue = Channel.CreateBounded<AccountMailMessage>(
        new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    internal async Task<bool> IsConfiguredAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM account_mail_settings)", connection);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal async Task<AccountMailSettingsView> GetSettingsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT host, port, username, protected_password IS NOT NULL, from_address FROM account_mail_settings", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new AccountMailSettingsView(true, reader.GetString(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetBoolean(3), reader.GetString(4))
            : new AccountMailSettingsView(false, null, null, null, false, null);
    }

    internal async Task SaveSettingsAsync(Guid actor, string host, int port, string? username, string? password, string fromAddress, CancellationToken cancellationToken)
    {
        // Without a usable credential key this throws CredentialProtectionException, which names the setting.
        byte[]? protectedPassword = null;
        if (!string.IsNullOrEmpty(password))
        {
            var plaintext = System.Text.Encoding.UTF8.GetBytes(password);
            try { protectedPassword = protector.Protect(plaintext, PasswordContext); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintext); }
        }
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO account_mail_settings (singleton, host, port, username, protected_password, from_address, updated_by, updated_at)
            VALUES (TRUE, @host, @port, @username, @password, @from, @actor, clock_timestamp())
            ON CONFLICT (singleton) DO UPDATE SET host=EXCLUDED.host, port=EXCLUDED.port, username=EXCLUDED.username,
                protected_password=COALESCE(EXCLUDED.protected_password, account_mail_settings.protected_password),
                from_address=EXCLUDED.from_address, updated_by=EXCLUDED.updated_by, updated_at=EXCLUDED.updated_at
            """, connection, transaction);
        command.Parameters.AddWithValue("host", host);
        command.Parameters.AddWithValue("port", port);
        command.Parameters.Add("username", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(username) ? DBNull.Value : username;
        command.Parameters.Add("password", NpgsqlDbType.Bytea).Value = (object?)protectedPassword ?? DBNull.Value;
        command.Parameters.AddWithValue("from", fromAddress);
        command.Parameters.AddWithValue("actor", actor);
        await command.ExecuteNonQueryAsync(cancellationToken);
        // Spec 20.1 audits service changes; the record names the change, never a setting's value.
        await AccountStore.AuditAsync(connection, transaction, actor, "mail.settings.save", null, "mail", "applied",
            new { passwordReplaced = protectedPassword is not null }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal async Task ClearSettingsAsync(Guid actor, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM account_mail_settings", connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AccountStore.AuditAsync(connection, transaction, actor, "mail.settings.clear", null, "mail", "applied", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal void QueuePasswordReset(string to, string capability) => Queue(new PasswordResetMail(to, capability));

    internal void QueueEmailVerification(string to, string capability) => Queue(new EmailVerificationMail(to, capability));

    private void Queue(AccountMailMessage message)
    {
        if (!_queue.Writer.TryWrite(message) && logger.IsEnabled(LogLevel.Warning))
            logger.LogWarning("Account mail queue is full; a recovery message was dropped.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                await SendAsync(message, deadline.Token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // Never the address, link or body: those are credentials.
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning("Account mail delivery failed: {Reason}", exception.GetType().Name);
            }
        }
    }

    private async Task SendAsync(AccountMailMessage message, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT host, port, username, protected_password, from_address FROM account_mail_settings", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return;
        var host = reader.GetString(0);
        var port = reader.GetInt32(1);
        var username = reader.IsDBNull(2) ? null : reader.GetString(2);
        var password = reader.IsDBNull(3) ? null : System.Text.Encoding.UTF8.GetString(protector.Unprotect(reader.GetFieldValue<byte[]>(3), PasswordContext, MaximumPasswordBytes));
        var from = reader.GetString(4);

        var (subject, body) = message switch
        {
            PasswordResetMail => ("Reset your Harness password",
                $"Use this link within 30 minutes to choose a new password:\n\n{await links.PasswordResetAsync(message.Capability, cancellationToken)}\n\nIf you did not ask for this, you can ignore this message."),
            _ => ("Confirm your Harness recovery address",
                $"Use this link within 24 hours to confirm this address for account recovery:\n\n{await links.EmailVerificationAsync(message.Capability, cancellationToken)}")
        };
        var mime = new MimeMessage();
        mime.From.Add(MailboxAddress.Parse(from));
        mime.To.Add(MailboxAddress.Parse(message.To));
        mime.Subject = subject;
        mime.Body = new TextPart("plain") { Text = body };
        using var client = new SmtpClient();
        // Implicit TLS on 465, required STARTTLS otherwise. Certificates verify against the system store.
        await client.ConnectAsync(host, port, port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, cancellationToken);
        if (username is not null) await client.AuthenticateAsync(username, password ?? "", cancellationToken);
        await client.SendAsync(mime, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }
}

/// <summary>One-time consumption of password-reset tokens and recovery-address verification.</summary>
internal sealed class AccountResetStore(IConfiguration configuration, TimeProvider timeProvider)
{
    private static readonly TimeSpan EmailVerificationLifetime = TimeSpan.FromHours(24);
    private string _connectionString => ConfigurationValue.Required(
        configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    /// <summary>
    /// Spends a verified reset token, sets the new password and ends every session, in one transaction under the account's row
    /// (spec 5.3, AC06): an abort or failure anywhere leaves the link unspent and the password unchanged. Only for the credentials
    /// the token was verified against, so a change since then refuses it.
    /// </summary>
    internal async Task<bool> CompleteResetAsync(Guid userId, string token, string verifiedStamp, string passwordHash, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var account = new NpgsqlCommand("SELECT 1 FROM users WHERE id=@user AND state='active' FOR NO KEY UPDATE", connection, transaction))
        {
            account.Parameters.AddWithValue("user", userId);
            if (await account.ExecuteScalarAsync(cancellationToken) is null) return false;
        }
        await using (var consume = new NpgsqlCommand("""
            INSERT INTO password_reset_consumptions (token_hash, user_id) VALUES (@hash, @user)
            ON CONFLICT (token_hash) DO NOTHING
            """, connection, transaction))
        {
            consume.Parameters.AddWithValue("hash", AccountCapability.Hash(token));
            consume.Parameters.AddWithValue("user", userId);
            if (await consume.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        await using (var credentials = new NpgsqlCommand("""
            UPDATE user_credentials SET password_hash=@password, security_stamp=@next WHERE user_id=@user AND security_stamp=@verified
            """, connection, transaction))
        {
            credentials.Parameters.AddWithValue("password", passwordHash);
            credentials.Parameters.AddWithValue("next", Guid.NewGuid().ToString("N"));
            credentials.Parameters.AddWithValue("user", userId);
            credentials.Parameters.AddWithValue("verified", verifiedStamp);
            if (await credentials.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        await using (var revoke = new NpgsqlCommand(
            "UPDATE user_sessions SET revoked_at=clock_timestamp() WHERE user_id=@user AND revoked_at IS NULL", connection, transaction))
        {
            revoke.Parameters.AddWithValue("user", userId);
            await revoke.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal async Task<string> BeginEmailChangeAsync(Guid userId, string email, CancellationToken cancellationToken)
    {
        var capability = AccountCapability.Create();
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var retire = new NpgsqlCommand(
            "UPDATE account_email_verifications SET consumed_at=clock_timestamp() WHERE user_id=@user AND consumed_at IS NULL", connection, transaction))
        {
            retire.Parameters.AddWithValue("user", userId);
            await retire.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO account_email_verifications (token_hash, user_id, normalized_email, expires_at)
            VALUES (@hash, @user, @email, @expires)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("hash", AccountCapability.Hash(capability));
            insert.Parameters.AddWithValue("user", userId);
            insert.Parameters.AddWithValue("email", email);
            insert.Parameters.AddWithValue("expires", timeProvider.GetUtcNow() + EmailVerificationLifetime);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return capability;
    }

    // Changing the address rotates the security stamp, which invalidates reset tokens sent to the old address. Sessions that were
    // current move to the new stamp; a session an earlier change fenced stays fenced.
    internal async Task<bool> CompleteEmailChangeAsync(string capability, CancellationToken cancellationToken)
    {
        if (!AccountCapability.IsWellFormed(capability)) return false;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Guid userId;
        string email;
        await using (var claim = new NpgsqlCommand("""
            UPDATE account_email_verifications SET consumed_at=clock_timestamp()
            WHERE token_hash=@hash AND consumed_at IS NULL AND expires_at>@now
            RETURNING user_id, normalized_email
            """, connection, transaction))
        {
            claim.Parameters.AddWithValue("hash", AccountCapability.Hash(capability));
            claim.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return false;
            userId = reader.GetGuid(0);
            email = reader.GetString(1);
        }
        // A new concurrency stamp, so an account update read before this fails rather than writing the old address back.
        await using (var update = new NpgsqlCommand("""
            UPDATE users SET recovery_email=@email, normalized_recovery_email=lower(@email), recovery_email_confirmed=TRUE,
                concurrency_stamp=@next, updated_at=clock_timestamp()
            WHERE id=@user AND state NOT IN ('deleting')
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("email", email);
            update.Parameters.AddWithValue("next", Guid.NewGuid().ToString("N"));
            update.Parameters.AddWithValue("user", userId);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        string current;
        await using (var credentials = new NpgsqlCommand(
            "SELECT security_stamp FROM user_credentials WHERE user_id=@user FOR UPDATE", connection, transaction))
        {
            credentials.Parameters.AddWithValue("user", userId);
            current = (string)(await credentials.ExecuteScalarAsync(cancellationToken))!;
        }
        await using (var rotate = new NpgsqlCommand("""
            UPDATE user_sessions SET security_stamp=@stamp WHERE user_id=@user AND revoked_at IS NULL AND security_stamp=@current;
            UPDATE user_credentials SET security_stamp=@stamp WHERE user_id=@user
            """, connection, transaction))
        {
            rotate.Parameters.AddWithValue("stamp", Guid.NewGuid().ToString("N"));
            rotate.Parameters.AddWithValue("user", userId);
            rotate.Parameters.AddWithValue("current", current);
            await rotate.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
