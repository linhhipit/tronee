#!/usr/bin/env bash

# Synthetic SQL probes executed by migration-integration.sh against its throwaway database.

migration_catalog_sql() {
    cat <<'SQL'
\pset pager off
DO $$
DECLARE
    expected_tables text[] := ARRAY[
        'AdminAuditEvents', 'AdminMfaEnrollments', 'AdminPermissionGrants', 'AdministrativeProvinces', 'AdministrativeWards',
        'Amenities', 'AuthSessions', 'AuthUsers', 'BankAccountConnections', 'BankAccounts', 'BankTransactionConflicts', 'BankTransactions',
        'BillingServiceTypes', 'ChatMessageAttachments', 'ChatMessages',
        'ContractAppendices', 'ContractAppendixChanges', 'ContractEarlyEnds', 'ContractFiles', 'ContractOccupancyInvitations', 'ContractOccupants',
        'ContractSignatures', 'ContractSigningSessions', 'ContractTemplates',
        'ConversationParticipants', 'Conversations', 'ExternalLogins', 'FavoriteListings',
        'IdentityDocumentClaims', 'InvoiceItems', 'InvoiceRevisions', 'Invoices', 'KycSessions', 'ListingMedia', 'Notifications', 'OutboxMessages',
        'PaymentRequests', 'RefreshCredentials', 'RentalContracts', 'RentalDeposits', 'RentalProperties', 'RentalPropertyAmenities', 'RentalPropertyApplications', 'RentalPropertyEvidence',
        'RentalPropertyLegalDocuments', 'RentalPropertyPolicies', 'RentalPropertyReviewDecisions',
        'RentalPropertyServicePricePublications', 'RentalPropertyServicePrices', 'RentalPropertyTypes',
        'RentalRequests', 'RoomAmenities', 'RoomPriceTiers', 'Rooms', 'SupportCaseStatusHistory', 'SupportCases', 'UserIdentities', '__EFMigrationsHistory'
    ];
    missing text;
BEGIN
    IF (SELECT array_agg(tablename::text ORDER BY tablename COLLATE "C") FROM pg_tables
        WHERE schemaname = 'public') IS DISTINCT FROM expected_tables THEN
        RAISE EXCEPTION 'Unexpected list of migrated tables';
    END IF;

    IF (SELECT array_agg("MigrationId"::text ORDER BY "MigrationId") FROM "__EFMigrationsHistory")
        IS DISTINCT FROM ARRAY[
            '20261221034246_CreateAuthFoundation',
            '20261221155322_CreateNotifications',
            '20261221155522_CreatePropertyFoundation',
            '20261221204013_CreateListingMedia',
            '20261222000400_SeparateRoomPublicationFlag',
            '20261223140808_AddAdminMfaAndAudit',
            '20261223230146_CreateKycTables',
            '20261224103052_AddListingPublishedAt',
            '20261224155608_CreateRentalRequests',
            '20261224163004_CreateChat',
            '20261225025556_CreateAmenities',
            '20261225065610_CreateFavoriteListings',
            '20261225085057_CreateRentalContracts',
            '20261225132213_CreateChatMessageAttachments',
            '20261225170549_CreateInvoices',
            '20261225215459_CreateSupportCases',
            '20261225224613_AddContractAppendices',
            '20261227015548_CreatePayments',
            '20261227055358_PreservePaymentInstants',
            '20261227112315_RetainBankTransactionConflicts',
            '20261229080321_RecordPhysicalReturn',
            '20261230010800_AddOccupancyInvitations',
            '20261230043000_AddContractEarlyEnds',
            '20261230053700_AddTransferExpiry'
        ] THEN
        RAISE EXCEPTION 'Unexpected migration history';
    END IF;

    SELECT string_agg(want.name, ', ') INTO missing
    FROM (VALUES
        ('AdminAuditEvents', 'CK_AdminAuditEvents_Values', 'c'),
        ('AdminAuditEvents', 'FK_AdminAuditEvents_AuthUsers_ActorUserId', 'f'),
        ('AdminMfaEnrollments', 'CK_AdminMfaEnrollments_ActiveCredential', 'c'),
        ('AdminMfaEnrollments', 'CK_AdminMfaEnrollments_Attempts', 'c'),
        ('AdminMfaEnrollments', 'CK_AdminMfaEnrollments_Status', 'c'),
        ('AdminMfaEnrollments', 'FK_AdminMfaEnrollments_AuthUsers_AdminUserId', 'f'),
        ('AdminPermissionGrants', 'CK_AdminPermissionGrants_Scope', 'c'),
        ('AdminPermissionGrants', 'CK_AdminPermissionGrants_Times', 'c'),
        ('AdminPermissionGrants', 'FK_AdminPermissionGrants_AuthUsers_AdminUserId', 'f'),
        ('Amenities', 'CK_Amenities_Values', 'c'),
        ('AuthSessions', 'CK_AuthSessions_Times', 'c'),
        ('AuthSessions', 'FK_AuthSessions_AuthUsers_UserId', 'f'),
        ('AuthUsers', 'CK_AuthUsers_Role', 'c'),
        ('AuthUsers', 'CK_AuthUsers_Verification', 'c'),
        ('ChatMessageAttachments', 'CK_ChatMessageAttachments_FileName', 'c'),
        ('ChatMessageAttachments', 'CK_ChatMessageAttachments_MimeType', 'c'),
        ('ChatMessageAttachments', 'CK_ChatMessageAttachments_SizeBytes', 'c'),
        ('ChatMessageAttachments', 'FK_ChatMessageAttachments_ChatMessages_ChatMessageId', 'f'),
        ('ChatMessages', 'CK_ChatMessages_Content', 'c'),
        ('ChatMessages', 'CK_ChatMessages_Sender', 'c'),
        ('ChatMessages', 'FK_ChatMessages_SenderParticipant', 'f'),
        ('BankAccounts', 'PK_BankAccounts', 'p'),
        ('BankAccounts', 'CK_BankAccounts_Details', 'c'),
        ('BankAccounts', 'FK_BankAccounts_AuthUsers_OwnerUserId', 'f'),
        ('BankAccountConnections', 'PK_BankAccountConnections', 'p'),
        ('BankAccountConnections', 'CK_BankAccountConnections_Details', 'c'),
        ('BankAccountConnections', 'FK_BankAccountConnections_BankAccounts_BankAccountId', 'f'),
        ('PaymentRequests', 'PK_PaymentRequests', 'p'),
        ('PaymentRequests', 'AK_PaymentRequests_Id_ConnectionId', 'u'),
        ('PaymentRequests', 'CK_PaymentRequests_Scope', 'c'),
        ('PaymentRequests', 'CK_PaymentRequests_Values', 'c'),
        ('PaymentRequests', 'FK_PaymentRequests_BankAccountConnections_ConnectionId', 'f'),
        ('PaymentRequests', 'FK_PaymentRequests_InvoiceRevisions_InvoiceId_Revision', 'f'),
        ('PaymentRequests', 'FK_PaymentRequests_RentalDeposits_RentalDepositId', 'f'),
        ('BankTransactions', 'PK_BankTransactions', 'p'),
        ('BankTransactions', 'CK_BankTransactions_Review', 'c'),
        ('BankTransactions', 'CK_BankTransactions_Values', 'c'),
        ('BankTransactions', 'FK_BankTransactions_BankAccountConnections_ConnectionId', 'f'),
        ('BankTransactions', 'FK_BankTransactions_PaymentRequests_PaymentRequestId_Connectio~', 'f'),
        ('ContractAppendices', 'CK_ContractAppendices_SigningClosed', 'c'),
        ('ContractAppendices', 'CK_ContractAppendices_Status', 'c'),
        ('ContractAppendices', 'FK_ContractAppendices_AuthUsers_CreatedByUserId', 'f'),
        ('ContractAppendices', 'FK_ContractAppendices_AuthUsers_TenantUserId', 'f'),
        ('ContractAppendices', 'FK_ContractAppendices_RentalContracts_RentalContractId', 'f'),
        ('ContractAppendixChanges', 'CK_ContractAppendixChanges_Values', 'c'),
        ('ContractFiles', 'CK_ContractFiles_Owner', 'c'),
        ('ContractFiles', 'CK_ContractFiles_Values', 'c'),
        ('ContractFiles', 'FK_ContractFiles_ContractAppendices_ContractAppendixId', 'f'),
        ('ContractFiles', 'FK_ContractFiles_RentalContracts_RentalContractId', 'f'),
        ('ContractOccupancyInvitations', 'CK_ContractOccupancyInvitations_Valid', 'c'),
        ('ContractOccupants', 'CK_ContractOccupants_Dates', 'c'),
        ('ContractOccupants', 'FK_ContractOccupants_AuthUsers_UserId', 'f'),
        ('ContractOccupants', 'FK_ContractOccupants_RentalContracts_RentalContractId', 'f'),
        ('ContractSignatures', 'CK_ContractSignatures_Party', 'c'),
        ('ContractSignatures', 'FK_ContractSignatures_AuthUsers_SignerUserId', 'f'),
        ('ContractSigningSessions', 'CK_ContractSigningSessions_Status', 'c'),
        ('ConversationParticipants', 'CK_ConversationParticipants_Role', 'c'),
        ('ConversationParticipants', 'CK_ConversationParticipants_Times', 'c'),
        ('ConversationParticipants', 'FK_ConversationParticipants_LastReadMessage', 'f'),
        ('Conversations', 'CK_Conversations_Type', 'c'),
        ('ExternalLogins', 'FK_ExternalLogins_AuthUsers_UserId', 'f'),
        ('FavoriteListings', 'CK_FavoriteListings_Target', 'c'),
        ('FavoriteListings', 'FK_FavoriteListings_AuthUsers_UserId', 'f'),
        ('FavoriteListings', 'FK_FavoriteListings_RentalProperties_RentalPropertyId', 'f'),
        ('FavoriteListings', 'FK_FavoriteListings_Rooms_RoomId', 'f'),
        ('IdentityDocumentClaims', 'AK_IdentityDocumentClaims_UserId_DocumentFingerprint', 'u'),
        ('IdentityDocumentClaims', 'CK_IdentityDocumentClaims_Fingerprint', 'c'),
        ('IdentityDocumentClaims', 'FK_IdentityDocumentClaims_AuthUsers_UserId', 'f'),
        ('InvoiceItems', 'CK_InvoiceItems_Details', 'c'),
        ('InvoiceItems', 'CK_InvoiceItems_Values', 'c'),
        ('InvoiceItems', 'FK_InvoiceItems_BillingServiceTypes_ServiceTypeId', 'f'),
        ('InvoiceItems', 'FK_InvoiceItems_InvoiceRevisions_InvoiceId_Revision', 'f'),
        ('InvoiceRevisions', 'CK_InvoiceRevisions_Revision', 'c'),
        ('InvoiceRevisions', 'FK_InvoiceRevisions_AuthUsers_IssuedByUserId', 'f'),
        ('InvoiceRevisions', 'FK_InvoiceRevisions_Invoices_InvoiceId', 'f'),
        ('Invoices', 'CK_Invoices_PaymentsClosed', 'c'),
        ('Invoices', 'CK_Invoices_Status', 'c'),
        ('Invoices', 'CK_Invoices_Values', 'c'),
        ('Invoices', 'FK_Invoices_AuthUsers_BillToUserId', 'f'),
        ('Invoices', 'FK_Invoices_RentalContracts_RentalContractId', 'f'),
        ('KycSessions', 'CK_KycSessions_Status', 'c'),
        ('KycSessions', 'CK_KycSessions_Times', 'c'),
        ('KycSessions', 'CK_KycSessions_Values', 'c'),
        ('KycSessions', 'FK_KycSessions_AuthUsers_UserId', 'f'),
        ('ListingMedia', 'CK_ListingMedia_CoverImage', 'c'),
        ('ListingMedia', 'CK_ListingMedia_MediaType', 'c'),
        ('ListingMedia', 'CK_ListingMedia_ObjectKey', 'c'),
        ('ListingMedia', 'CK_ListingMedia_Owner', 'c'),
        ('ListingMedia', 'FK_ListingMedia_RentalProperties_RentalPropertyId', 'f'),
        ('ListingMedia', 'FK_ListingMedia_Rooms_RoomId', 'f'),
        ('Notifications', 'CK_Notifications_ReadAt', 'c'),
        ('Notifications', 'CK_Notifications_Workspace', 'c'),
        ('Notifications', 'FK_Notifications_AuthUsers_RecipientUserId', 'f'),
        ('OutboxMessages', 'CK_OutboxMessages_Outcome', 'c'),
        ('OutboxMessages', 'FK_OutboxMessages_AuthUsers_RecipientUserId', 'f'),
        ('RefreshCredentials', 'FK_RefreshCredentials_AuthSessions_SessionId', 'f'),
        ('RentalContracts', 'CK_RentalContracts_PhysicalReturn', 'c'),
        ('RentalContracts', 'CK_RentalContracts_Status', 'c'),
        ('RentalContracts', 'CK_RentalContracts_Terms', 'c'),
        ('RentalContracts', 'FK_RentalContracts_AuthUsers_PrimaryTenantUserId', 'f'),
        ('RentalContracts', 'FK_RentalContracts_RentalRequests_RentalRequestId', 'f'),
        ('RentalDeposits', 'CK_RentalDeposits_Values', 'c'),
        ('RentalDeposits', 'FK_RentalDeposits_RentalRequests_RentalRequestId', 'f'),
        ('RentalProperties', 'CK_RentalProperties_Decision', 'c'),
        ('RentalPropertyAmenities', 'FK_RentalPropertyAmenities_Amenities_AmenityId', 'f'),
        ('RentalPropertyAmenities', 'FK_RentalPropertyAmenities_RentalProperties_RentalPropertyId', 'f'),
        ('RentalPropertyPolicies', 'CK_RentalPropertyPolicies_Terms', 'c'),
        ('RentalPropertyReviewDecisions', 'CK_RentalPropertyReviewDecisions_ExceptionReason', 'c'),
        ('RentalPropertyServicePrices', 'CK_RentalPropertyServicePrices_Values', 'c'),
        ('RentalRequests', 'CK_RentalRequests_Status', 'c'),
        ('RentalRequests', 'CK_RentalRequests_Target', 'c'),
        ('RentalRequests', 'CK_RentalRequests_Terms', 'c'),
        ('RentalRequests', 'FK_RentalRequests_AuthUsers_ApplicantUserId', 'f'),
        ('RentalRequests', 'FK_RentalRequests_RentalProperties_RentalPropertyId', 'f'),
        ('RentalRequests', 'FK_RentalRequests_Rooms_RoomId', 'f'),
        ('SupportCaseStatusHistory', 'CK_SupportCaseStatusHistory_Sequence', 'c'),
        ('SupportCaseStatusHistory', 'CK_SupportCaseStatusHistory_Status', 'c'),
        ('SupportCaseStatusHistory', 'FK_SupportCaseStatusHistory_AuthUsers_ChangedByUserId', 'f'),
        ('SupportCaseStatusHistory', 'FK_SupportCaseStatusHistory_SupportCases_SupportCaseId', 'f'),
        ('SupportCases', 'CK_SupportCases_Status', 'c'),
        ('SupportCases', 'CK_SupportCases_Text', 'c'),
        ('SupportCases', 'CK_SupportCases_Workspace', 'c'),
        ('SupportCases', 'FK_SupportCases_AuthUsers_RequesterUserId', 'f'),
        ('SupportCases', 'FK_SupportCases_Conversations_ConversationId', 'f'),
        ('RoomAmenities', 'FK_RoomAmenities_Amenities_AmenityId', 'f'),
        ('RoomAmenities', 'FK_RoomAmenities_Rooms_RoomId', 'f'),
        ('Rooms', 'CK_Rooms_Values', 'c'),
        ('UserIdentities', 'CK_UserIdentities_RevokedAt', 'c'),
        ('UserIdentities', 'CK_UserIdentities_Values', 'c'),
        ('UserIdentities', 'FK_UserIdentities_AuthUsers_UserId', 'f'),
        ('UserIdentities', 'FK_UserIdentities_IdentityDocumentClaims', 'f')
    ) AS want(table_name, name, kind)
    WHERE NOT EXISTS (
        SELECT FROM pg_constraint c
        WHERE c.conrelid = to_regclass(format('public.%I', want.table_name))
          AND c.conname = want.name AND c.contype::text = want.kind AND c.convalidated
    );
    IF missing IS NOT NULL THEN
        RAISE EXCEPTION 'Missing validated constraints: %', missing;
    END IF;

    -- SigningClosed can reject Expired before PostgreSQL evaluates the status check.
    IF NOT EXISTS (
        SELECT FROM pg_constraint c
        WHERE c.conrelid = 'public."ContractAppendices"'::regclass
          AND c.conname = 'CK_ContractAppendices_Status' AND c.contype = 'c' AND c.convalidated
          AND strpos(pg_get_constraintdef(c.oid), quote_literal('Expired')) > 0
    ) THEN
        RAISE EXCEPTION 'Missing Expired in CK_ContractAppendices_Status';
    END IF;

    IF (SELECT count(*) FROM pg_constraint
        WHERE conrelid IN ('public."BankAccounts"'::regclass, 'public."BankAccountConnections"'::regclass,
                           'public."PaymentRequests"'::regclass, 'public."BankTransactions"'::regclass)
          AND contype = 'f' AND confdeltype = 'r') <> 7 THEN
        RAISE EXCEPTION 'Expected seven payment foreign keys with ON DELETE RESTRICT';
    END IF;

-- Keep unmeasured legacy instants distinct from a measured zero remainder.
    SELECT string_agg(want.tick, ', ') INTO missing
    FROM (VALUES
        ('PaymentRequests', 'CreatedAt', 'CreatedAtTickRemainder'),
        ('BankTransactions', 'OccurredAt', 'OccurredAtTickRemainder'),
        ('BankTransactions', 'ObservedAt', 'ObservedAtTickRemainder')
    ) AS want(tbl, stamp, tick)
    WHERE NOT EXISTS (
        SELECT FROM pg_attribute a
        JOIN pg_attribute b ON b.attrelid = a.attrelid AND b.attname = want.stamp
        JOIN pg_constraint c ON c.conrelid = a.attrelid
        WHERE a.attrelid = to_regclass(format('public.%I', want.tbl))
          AND a.attname = want.tick AND a.atttypid = 'smallint'::regtype
          AND NOT a.attnotnull AND NOT a.atthasdef AND NOT a.attisdropped
          AND b.atttypid = 'timestamptz'::regtype AND b.attnotnull AND NOT b.attisdropped
          AND c.conname = format('CK_%s_%s', want.tbl, want.tick)
          AND c.contype = 'c' AND c.convalidated
          AND c.conkey @> ARRAY[a.attnum, b.attnum]
    );
    IF missing IS NOT NULL THEN
        RAISE EXCEPTION 'Unexpected payment timestamp columns or checks: %', missing;
    END IF;

    SELECT string_agg(want.name, ', ') INTO missing
    FROM (VALUES
            ('BankAccountConnections', 'IX_BankAccountConnections_BankAccountId', false, '"BankAccountId"'),
            ('BankAccountConnections', 'IX_BankAccountConnections_Provider_ExternalConnectionId', true, '"Provider", "ExternalConnectionId"'),
            ('BankAccounts', 'IX_BankAccounts_OwnerUserId', false, '"OwnerUserId"'),
            ('BankTransactions', 'IX_BankTransactions_ConnectionId_ExternalTransactionId', true, '"ConnectionId", "ExternalTransactionId"'),
            ('BankTransactions', 'IX_BankTransactions_ConnectionId_ReferenceCode', false, '"ConnectionId", "ReferenceCode"'),
            ('BankTransactions', 'IX_BankTransactions_PaymentRequestId_ConnectionId', false, '"PaymentRequestId", "ConnectionId"'),
            ('BankTransactions', 'IX_BankTransactions_ReportedDepositId', false, '"ReportedDepositId"'),
            ('BankTransactions', 'IX_BankTransactions_ReportedInvoiceId', false, '"ReportedInvoiceId"'),
            ('PaymentRequests', 'IX_PaymentRequests_ConnectionId_ReferenceCode', true, '"ConnectionId", "ReferenceCode"'),
            ('PaymentRequests', 'IX_PaymentRequests_InvoiceId', true, '"InvoiceId"'),
            ('PaymentRequests', 'IX_PaymentRequests_InvoiceId_Revision', false, '"InvoiceId", "Revision"'),
            ('PaymentRequests', 'IX_PaymentRequests_RentalDepositId', true, '"RentalDepositId"')
    ) AS want(tab, name, unique_key, cols)
    WHERE NOT EXISTS (
        SELECT FROM pg_indexes i WHERE i.schemaname = 'public'
        AND i.tablename = want.tab AND i.indexname = want.name
        AND (i.indexdef LIKE 'CREATE UNIQUE INDEX%') = want.unique_key
        AND right(i.indexdef, length(want.cols) + 2) = '(' || want.cols || ')'
    );
    IF missing IS NOT NULL THEN
        RAISE EXCEPTION 'Missing payment indexes: %', missing;
    END IF;

    IF NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_AdminPermissionGrants_ActiveScope'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%NULLS NOT DISTINCT%WHERE ("RevokedAt" IS NULL)'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_Rooms_ActiveNumber'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%WHERE ("DeletedAt" IS NULL)'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_Amenities_NormalizedName'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_RentalPropertyApplications_FirstOwner'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%WHERE%'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_OutboxMessages_Type_RecipientUserId_DeduplicationKey'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%NULLS NOT DISTINCT%'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_Notifications_RecipientUserId_CreatedAt_Id'
          AND indexdef LIKE '%("RecipientUserId", "CreatedAt" DESC, "Id" DESC)'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_Notifications_RecipientUserId_Workspace'
          AND indexdef LIKE '%("RecipientUserId", "Workspace") WHERE ("ReadAt" IS NULL)'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_ListingMedia_ObjectKey'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_ListingMedia_PropertyCover'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%WHERE%'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_ListingMedia_RoomCover'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%WHERE%'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_KycSessions_ActiveUser'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%WHERE ("CompletedAt" IS NULL)'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_KycSessions_Provider_ProviderSessionId'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%WHERE ("ProviderSessionId" IS NOT NULL)'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_UserIdentities_Provider_ProviderReference'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_Conversations_DirectPair'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%WHERE%'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_ConversationParticipants_Active'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%WHERE ("LeftAt" IS NULL)'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_ChatMessageAttachments_ObjectKey'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%("ObjectKey")'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_FavoriteListings_UserProperty'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%("UserId", "RentalPropertyId") WHERE ("RentalPropertyId" IS NOT NULL)'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_FavoriteListings_UserRoom'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%("UserId", "RoomId") WHERE ("RoomId" IS NOT NULL)'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_ContractAppendixChanges_OnePerTerm'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%("ContractAppendixId", "ChangeKey") WHERE%Occupant%'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_ContractFiles_ObjectKey'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_ContractSigningSessions_FullySignedFileId'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_SupportCases_CaseNumber'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%("CaseNumber")'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_SupportCases_ConversationId'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%("ConversationId")'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_Invoices_InvoiceNumber'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%'
    ) OR NOT EXISTS (
        SELECT FROM pg_indexes WHERE schemaname = 'public'
          AND indexname = 'IX_Invoices_OneInForcePerMonth'
          AND indexdef LIKE 'CREATE UNIQUE INDEX%("RentalContractId", "BillToUserId", "BillingMonth") WHERE%Cancelled%'
    ) OR NOT EXISTS (
        SELECT FROM information_schema.columns WHERE table_schema = 'public'
          AND table_name = 'Rooms' AND column_name = 'IsPublished'
          AND data_type = 'boolean' AND is_nullable = 'NO'
    ) OR 2 <> (
        SELECT count(*) FROM information_schema.columns WHERE table_schema = 'public'
          AND table_name IN ('RentalProperties', 'Rooms') AND column_name = 'PublishedAt'
          AND data_type = 'timestamp with time zone' AND is_nullable = 'YES'
    ) OR NOT EXISTS (
        SELECT FROM information_schema.columns WHERE table_schema = 'public'
          AND table_name = 'AuthSessions' AND column_name = 'AdminMfaVerifiedAt'
          AND data_type = 'timestamp with time zone' AND is_nullable = 'YES'
    ) OR NOT EXISTS (
        SELECT FROM pg_trigger WHERE tgrelid = 'public."AdminAuditEvents"'::regclass
          AND tgname = 'TR_AdminAuditEvents_AppendOnly' AND tgenabled = 'O'
    ) THEN
        RAISE EXCEPTION 'Missing expected indexes, audit trigger or nullable session MFA field';
    END IF;
END;
$$;

SELECT version();
SELECT current_database() AS database, inet_server_addr() IS NULL AS unix_socket,
       current_setting('listen_addresses') = '' AS tcp_disabled;

SELECT tablename AS table_name, tableowner AS owner
FROM pg_tables WHERE schemaname = 'public' ORDER BY tablename;

SELECT table_name, column_name, data_type, is_nullable, column_default
FROM information_schema.columns WHERE table_schema = 'public'
ORDER BY table_name, ordinal_position;

SELECT tablename AS table_name, indexname, indexdef
FROM pg_indexes WHERE schemaname = 'public' ORDER BY tablename, indexname;

SELECT r.relname AS table_name, c.conname, c.contype, pg_get_constraintdef(c.oid) AS definition
FROM pg_constraint c JOIN pg_class r ON r.oid = c.conrelid
JOIN pg_namespace n ON n.oid = r.relnamespace
WHERE n.nspname = 'public' ORDER BY r.relname, c.conname;

DO $check$
DECLARE
    tbl oid := 'public."BankTransactionConflicts"'::regclass;
    col text;
    parent text;
BEGIN
    FOR col,parent IN VALUES ('BankTransactionId','BankTransactions'),('PaymentRequestId','PaymentRequests') LOOP
        IF NOT EXISTS (
            SELECT FROM pg_constraint c
            JOIN pg_attribute a ON a.attrelid=tbl AND a.attname=col
            JOIN pg_attribute b ON b.attrelid=c.confrelid AND b.attname='Id'
            WHERE c.conrelid=tbl AND c.contype='f' AND c.convalidated AND c.confdeltype='r'
            AND c.confrelid=format('public.%I',parent)::regclass
            AND c.conkey=ARRAY[a.attnum] AND c.confkey=ARRAY[b.attnum]
            AND a.attnotnull=(col='BankTransactionId')
        ) THEN RAISE EXCEPTION 'Missing conflict FK %',col; END IF;
    END LOOP;
    FOREACH col IN ARRAY ARRAY['BankTransactionId','PaymentRequestId','ReportedInvoiceId','ReportedDepositId'] LOOP
        IF NOT EXISTS (
            SELECT FROM pg_index i JOIN pg_attribute a ON a.attrelid=tbl AND a.attname=col
            WHERE i.indrelid=tbl AND i.indisvalid AND i.indisready AND NOT i.indisunique
            AND i.indnatts=1 AND i.indkey[0]=a.attnum AND i.indpred IS NULL
        ) THEN RAISE EXCEPTION 'Missing conflict index %',col; END IF;
    END LOOP;
    IF (SELECT count(*) FROM pg_constraint WHERE conrelid=tbl AND contype='c' AND convalidated
        AND conname IN ('CK_BankTransactionConflicts_Values','CK_BankTransactionConflicts_Instants')) <> 2 THEN
        RAISE EXCEPTION 'Missing conflict checks';
    END IF;
END;
$check$;

DO $check$
DECLARE
    tbl oid := 'public."ContractOccupancyInvitations"'::regclass;
    want record;
BEGIN
    IF (SELECT array_agg(attname::text || ':' || atttypid::regtype::text ORDER BY attname COLLATE "C")
        FROM pg_attribute WHERE attrelid = tbl AND attnum > 0 AND NOT attisdropped)
        IS DISTINCT FROM ARRAY['CreatedAt:timestamp with time zone', 'Id:uuid', 'IssuerId:uuid',
                               'MoveInDate:date', 'RentalContractId:uuid', 'UserId:uuid']
        OR EXISTS (SELECT FROM pg_attribute WHERE attrelid = tbl AND attnum > 0 AND NOT attisdropped AND NOT attnotnull)
        OR NOT EXISTS (
            SELECT FROM pg_constraint c JOIN pg_attribute a ON a.attrelid = tbl AND a.attname = 'Id'
            WHERE c.conrelid = tbl AND c.contype = 'p' AND c.conkey = ARRAY[a.attnum]
        ) THEN
        RAISE EXCEPTION 'Unexpected occupancy invitation columns or primary key';
    END IF;

    FOR want IN SELECT * FROM (VALUES
        ('FK_StayInvites_Contract', 'RentalContractId', 'RentalContracts', 'RentalRequestId'),
        ('FK_StayInvites_Issuer', 'IssuerId', 'AuthUsers', 'Id'),
        ('FK_StayInvites_User', 'UserId', 'AuthUsers', 'Id')
    ) AS fk(name, col, parent, target) LOOP
        IF NOT EXISTS (
            SELECT FROM pg_constraint c
            JOIN pg_attribute a ON a.attrelid = tbl AND a.attname = want.col
            JOIN pg_attribute b ON b.attrelid = c.confrelid AND b.attname = want.target
            WHERE c.conrelid = tbl AND c.conname = want.name AND c.contype = 'f'
              AND c.convalidated AND c.confdeltype = 'r'
              AND c.confrelid = format('public.%I', want.parent)::regclass
              AND c.conkey = ARRAY[a.attnum] AND c.confkey = ARRAY[b.attnum]
        ) THEN
            RAISE EXCEPTION 'Missing or incorrect occupancy invitation FK %', want.name;
        END IF;
    END LOOP;

    FOR want IN SELECT * FROM (VALUES
        ('IX_StayInvites_Contract_User_Date', true, ARRAY['RentalContractId', 'UserId', 'MoveInDate']),
        ('IX_StayInvites_Issuer', false, ARRAY['IssuerId']),
        ('IX_StayInvites_User', false, ARRAY['UserId'])
    ) AS idx(name, is_unique, cols) LOOP
        IF NOT EXISTS (
            SELECT FROM pg_index i
            WHERE i.indrelid = tbl AND i.indexrelid = to_regclass(format('public.%I', want.name))
              AND i.indisvalid AND i.indisready AND i.indisunique = want.is_unique
              AND i.indpred IS NULL AND i.indexprs IS NULL AND i.indnkeyatts = cardinality(want.cols)
              AND ARRAY(SELECT a.attname::text FROM unnest(i.indkey) WITH ORDINALITY AS k(num, pos)
                        JOIN pg_attribute a ON a.attrelid = tbl AND a.attnum = k.num ORDER BY k.pos) = want.cols
        ) THEN
            RAISE EXCEPTION 'Missing or incorrect occupancy invitation index %', want.name;
        END IF;
    END LOOP;
END;
$check$;

DO $check$
DECLARE
    tbl regclass := 'public."ContractEarlyEnds"'::regclass;
    mismatched text;
    want record;
BEGIN
    SELECT string_agg(coalesce(expected.col, actual.col), ', ') INTO mismatched
    FROM (VALUES
        ('RentalContractId', 'uuid', true),
        ('ProposalId', 'uuid', true),
        ('ProposedBy', 'uuid', true),
        ('ProposedAt', 'timestamp with time zone', true),
        ('ProposedAtTicks', 'smallint', true),
        ('EndDate', 'date', true),
        ('PaymentPlan', 'text', true),
        ('DepositPlan', 'text', true),
        ('AppliedCount', 'integer', true),
        ('OriginalStartDate', 'date', true),
        ('OriginalEndDate', 'date', true),
        ('OriginalMonthlyRent', 'numeric(14,2)', true),
        ('OriginalPaymentDay', 'integer', true),
        ('OriginalOccupantCount', 'integer', true),
        ('OriginalRules', 'text', false),
        ('Tenant', 'uuid', true),
        ('Landlord', 'uuid', true),
        ('LandlordConfirmedAt', 'timestamp with time zone', false),
        ('LandlordConfirmedAtTicks', 'smallint', false),
        ('TenantConfirmedAt', 'timestamp with time zone', false),
        ('TenantConfirmedAtTicks', 'smallint', false),
        ('DeclinedBy', 'uuid', false),
        ('DeclinedAt', 'timestamp with time zone', false),
        ('DeclinedAtTicks', 'smallint', false),
        ('SupersededByAppendixId', 'uuid', false)
    ) AS expected(col, data_type, required)
    FULL JOIN (
        SELECT attname::text AS col, format_type(atttypid, atttypmod) AS data_type, attnotnull AS required
        FROM pg_attribute WHERE attrelid = tbl AND attnum > 0 AND NOT attisdropped
    ) AS actual USING (col)
    WHERE actual.data_type IS DISTINCT FROM expected.data_type
       OR actual.required IS DISTINCT FROM expected.required;
    IF mismatched IS NOT NULL THEN
        RAISE EXCEPTION 'Unexpected early end columns: %', mismatched;
    END IF;

    IF NOT EXISTS (
        SELECT FROM pg_constraint c
        JOIN pg_attribute a ON a.attrelid = tbl AND a.attname = 'RentalContractId'
        JOIN pg_attribute b ON b.attrelid = tbl AND b.attname = 'ProposalId'
        WHERE c.conrelid = tbl AND c.contype = 'p' AND c.conkey = ARRAY[a.attnum, b.attnum]
          AND NOT a.atthasdef AND NOT b.atthasdef
    ) THEN
        RAISE EXCEPTION 'Expected early end primary key (RentalContractId, ProposalId) without defaults';
    END IF;

    IF (SELECT count(*) FROM pg_constraint WHERE conrelid = tbl AND contype = 'f') <> 4 THEN
        RAISE EXCEPTION 'Expected four early end foreign keys';
    END IF;
    FOR want IN SELECT * FROM (VALUES
        ('RentalContractId', 'RentalContracts', 'RentalRequestId'),
        ('Tenant', 'AuthUsers', 'Id'),
        ('Landlord', 'AuthUsers', 'Id'),
        ('SupersededByAppendixId', 'ContractAppendices', 'Id')
    ) AS fk(col, parent, target) LOOP
        IF NOT EXISTS (
            SELECT FROM pg_constraint c
            JOIN pg_attribute a ON a.attrelid = tbl AND a.attname = want.col
            JOIN pg_attribute b ON b.attrelid = c.confrelid AND b.attname = want.target
            WHERE c.conrelid = tbl AND c.contype = 'f' AND c.convalidated AND c.confdeltype = 'r'
              AND c.confrelid = format('public.%I', want.parent)::regclass
              AND c.conkey = ARRAY[a.attnum] AND c.confkey = ARRAY[b.attnum]
        ) THEN
            RAISE EXCEPTION 'Missing or incorrect early end FK on %', want.col;
        END IF;
    END LOOP;
END;
$check$;

SELECT * FROM public."__EFMigrationsHistory" ORDER BY "MigrationId";
SQL
}

migration_runtime_sql() {
    cat <<'SQL'
BEGIN;

DO $$
DECLARE
    operation text;
BEGIN
    IF current_user <> 'tronee_runtime' OR session_user <> 'tronee_runtime' THEN
        RAISE EXCEPTION 'Expected the runtime login role';
    END IF;

    FOREACH operation IN ARRAY ARRAY[
        'CREATE TABLE public.runtime_ddl_probe (id integer)',
        'ALTER TABLE "AuthUsers" ADD COLUMN runtime_ddl_probe integer',
        'DROP TABLE "RefreshCredentials"',
        'SELECT * FROM "__EFMigrationsHistory"',
        'UPDATE "AdminAuditEvents" SET "Reason" = ''changed''',
        'DELETE FROM "AdminAuditEvents"',
        'TRUNCATE "AdminAuditEvents"',
        'UPDATE "RentalPropertyReviewDecisions" SET "Reason" = ''changed''',
        'DELETE FROM "RentalPropertyReviewDecisions"',
        'DELETE FROM "IdentityDocumentClaims"',
        'DELETE FROM "RentalRequests"',
        'DELETE FROM "RentalDeposits"',
        'UPDATE "ChatMessages" SET "Body" = ''changed''',
        'DELETE FROM "ChatMessages"',
        'UPDATE "ChatMessageAttachments" SET "FileName" = ''changed''',
        'DELETE FROM "ChatMessageAttachments"',
        'UPDATE "Conversations" SET "Title" = ''changed''',
        'DELETE FROM "Conversations"',
        'DELETE FROM "ConversationParticipants"',
        'DELETE FROM "Amenities"',
        'UPDATE "RentalPropertyAmenities" SET "AmenityId" = 1',
        'UPDATE "RoomAmenities" SET "AmenityId" = 1',
        'UPDATE "FavoriteListings" SET "CreatedAt" = now()',
        'DELETE FROM "ContractAppendices"',
        'UPDATE "ContractAppendixChanges" SET "NewValue" = NULL',
        'DELETE FROM "ContractAppendixChanges"',
        'INSERT INTO "ContractEarlyEnds" DEFAULT VALUES',
        'UPDATE "ContractEarlyEnds" SET "DeclinedAt" = now()',
        'DELETE FROM "ContractEarlyEnds"',
        'UPDATE "ContractOccupancyInvitations" SET "MoveInDate" = CURRENT_DATE',
        'DELETE FROM "ContractOccupancyInvitations"',
        'UPDATE "ContractOccupants" SET "MoveOutDate" = NULL',
        'DELETE FROM "ContractOccupants"',
        'INSERT INTO "ContractFiles" DEFAULT VALUES',
        'UPDATE "ContractFiles" SET "ObjectKey" = NULL',
        'DELETE FROM "ContractFiles"',
        'INSERT INTO "ContractSignatures" DEFAULT VALUES',
        'UPDATE "ContractSignatures" SET "SignedAt" = NULL',
        'DELETE FROM "ContractSignatures"',
        'INSERT INTO "ContractSigningSessions" DEFAULT VALUES',
        'UPDATE "ContractSigningSessions" SET "Status" = NULL',
        'DELETE FROM "ContractSigningSessions"',
        'INSERT INTO "RentalContracts" DEFAULT VALUES',
        'UPDATE "RentalContracts" SET "Status" = NULL',
        'DELETE FROM "RentalContracts"',
        'DELETE FROM "Invoices"',
        'UPDATE "InvoiceItems" SET "Amount" = 0',
        'DELETE FROM "InvoiceItems"',
        'UPDATE "InvoiceRevisions" SET "IssuedAt" = now()',
        'DELETE FROM "InvoiceRevisions"',
        'DELETE FROM "SupportCases"',
        'UPDATE "SupportCaseStatusHistory" SET "ChangedAt" = now()',
        'DELETE FROM "SupportCaseStatusHistory"'
    ] LOOP
        BEGIN
            EXECUTE operation;
            RAISE EXCEPTION 'Runtime unexpectedly succeeded: %', operation;
        EXCEPTION WHEN insufficient_privilege THEN
            RAISE NOTICE 'PASS % (SQLSTATE %)', operation, SQLSTATE;
        END;
    END LOOP;
END;
$$;

INSERT INTO "AuthUsers" ("Id", "Email", "NormalizedEmail", "DisplayName", "CreatedAt")
VALUES ('50000000-0000-0000-0000-000000000001', 'runtime@example.invalid', 'RUNTIME@EXAMPLE.INVALID',
        'Runtime fixture', '2026-12-21T00:00:00Z');
UPDATE "AuthUsers" SET "DisplayName" = 'Updated runtime fixture'
WHERE "Id" = '50000000-0000-0000-0000-000000000001';

DO $$
BEGIN
    IF (SELECT "DisplayName" FROM "AuthUsers" WHERE "Id" = '50000000-0000-0000-0000-000000000001')
        IS DISTINCT FROM 'Updated runtime fixture' THEN
        RAISE EXCEPTION 'Runtime DML did not persist in the transaction';
    END IF;
END;
$$;

DELETE FROM "AuthUsers" WHERE "Id" = '50000000-0000-0000-0000-000000000001';
DO $$
BEGIN
    IF EXISTS (SELECT FROM "AuthUsers" WHERE "Id" = '50000000-0000-0000-0000-000000000001') THEN
        RAISE EXCEPTION 'Runtime delete did not complete';
    END IF;
    RAISE NOTICE 'PASS runtime INSERT, UPDATE, SELECT and DELETE';
    PERFORM FROM "RentalContracts", "ContractFiles", "ContractSigningSessions", "ContractSignatures";
    PERFORM FROM "ContractAppendices", "ContractAppendixChanges", "ContractOccupants";
    PERFORM * FROM "ContractEarlyEnds" LIMIT 1;
    RAISE NOTICE 'PASS runtime reads the contract tables';
    PERFORM FROM "Invoices", "InvoiceItems", "InvoiceRevisions";
    IF EXISTS (
        SELECT FROM (VALUES ('BankAccounts', false), ('BankAccountConnections', false),
                            ('PaymentRequests', true), ('BankTransactions', true), ('BankTransactionConflicts', true)) AS perms(tab, can_insert)
        WHERE NOT has_table_privilege(format('public.%I', tab), 'SELECT')
           OR has_table_privilege(format('public.%I', tab), 'INSERT') <> can_insert
           OR has_table_privilege(format('public.%I', tab), 'UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER, MAINTAIN')
    ) THEN
        RAISE EXCEPTION 'Unexpected payment table access for runtime';
    END IF;
    PERFORM FROM "SupportCases", "SupportCaseStatusHistory";
    RAISE NOTICE 'PASS runtime reads the invoice tables';
END;
$$;

DO $check$
DECLARE
    tbl oid := 'public."BankTransactionConflicts"'::regclass;
    op text;
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='tronee_runtime' AND (rolsuper OR rolbypassrls))
        OR pg_has_role('tronee_runtime', (SELECT relowner FROM pg_class WHERE oid=tbl), 'USAGE')
        OR has_schema_privilege('tronee_runtime','public','CREATE')
        OR NOT has_schema_privilege('tronee_runtime','public','USAGE') THEN
        RAISE EXCEPTION 'Unexpected runtime role or schema privileges';
    END IF;
    FOREACH op IN ARRAY ARRAY['SELECT','INSERT','UPDATE','DELETE','TRUNCATE','REFERENCES','TRIGGER','MAINTAIN'] LOOP
        IF has_table_privilege('tronee_runtime',tbl,op) IS DISTINCT FROM (op IN ('SELECT','INSERT'))
            OR has_table_privilege('tronee_runtime',tbl,op || ' WITH GRANT OPTION') THEN
            RAISE EXCEPTION 'Unexpected conflict privilege %',op;
        END IF;
    END LOOP;
    IF has_any_column_privilege('tronee_runtime',tbl,'UPDATE, REFERENCES')
        OR has_any_column_privilege('tronee_runtime',tbl,'SELECT WITH GRANT OPTION, INSERT WITH GRANT OPTION') THEN
        RAISE EXCEPTION 'Unexpected conflict column privileges';
    END IF;
END;
$check$;

DO $check$
DECLARE
    tbl regclass;
    can_insert boolean;
    op text;
BEGIN
    FOR tbl, can_insert IN VALUES ('public."ContractOccupancyInvitations"'::regclass, true),
                                  ('public."ContractOccupants"'::regclass, true),
                                  ('public."RentalContracts"'::regclass, false),
                                  ('public."ContractEarlyEnds"'::regclass, false) LOOP
        FOREACH op IN ARRAY ARRAY['SELECT','INSERT','UPDATE','DELETE','TRUNCATE','REFERENCES','TRIGGER','MAINTAIN'] LOOP
            IF has_table_privilege(tbl, op) IS DISTINCT FROM (op = 'SELECT' OR (can_insert AND op = 'INSERT'))
                OR has_table_privilege(tbl, op || ' WITH GRANT OPTION') THEN
                RAISE EXCEPTION 'Unexpected runtime privilege % on %', op, tbl;
            END IF;
        END LOOP;
        IF has_any_column_privilege(tbl, 'UPDATE, REFERENCES, SELECT WITH GRANT OPTION, INSERT WITH GRANT OPTION')
            OR (NOT can_insert AND has_any_column_privilege(tbl, 'INSERT')) THEN
            RAISE EXCEPTION 'Unexpected runtime column privileges on %', tbl;
        END IF;
    END LOOP;
END;
$check$;

-- The row check must reject each invalid invitation before FK triggers inspect the synthetic IDs.
DO $check$
DECLARE
    issuer uuid := gen_random_uuid();
    invitee uuid := gen_random_uuid();
    probe record;
    violated text;
BEGIN
    FOR probe IN SELECT * FROM (VALUES
        (issuer, CURRENT_DATE, now()),
        (invitee, 'infinity'::date, now()),
        (invitee, '-infinity'::date, now()),
        (invitee, CURRENT_DATE, 'infinity'::timestamptz),
        (invitee, CURRENT_DATE, '-infinity'::timestamptz)
    ) AS invalid(recipient, move_in, created_at) LOOP
        BEGIN
            INSERT INTO "ContractOccupancyInvitations" ("Id", "RentalContractId", "IssuerId", "UserId", "MoveInDate", "CreatedAt")
            VALUES (gen_random_uuid(), gen_random_uuid(), issuer, probe.recipient, probe.move_in, probe.created_at);
            RAISE EXCEPTION 'Runtime stored an invalid occupancy invitation';
        EXCEPTION WHEN check_violation THEN
            GET STACKED DIAGNOSTICS violated = CONSTRAINT_NAME;
            IF violated IS DISTINCT FROM 'CK_ContractOccupancyInvitations_Valid' THEN
                RAISE EXCEPTION 'Unexpected occupancy invitation constraint %', violated;
            END IF;
        END;
    END LOOP;
END;
$check$;

-- No appendix can be signed or applied, even by direct SQL, until the signing package removes this constraint.
DO $$
DECLARE
    closed text;
    violated text;
BEGIN
    FOREACH closed IN ARRAY ARRAY['PendingSignatures', 'AwaitingDocument', 'Signed', 'Applied', 'Withdrawn', 'Declined', 'Conflict', 'Expired'] LOOP
        BEGIN
            INSERT INTO "ContractAppendices" ("Id", "RentalContractId", "CreatedByUserId", "TenantUserId", "EffectiveDate", "Status", "CreatedAt")
            VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), '2027-01-01', closed, now());
            RAISE EXCEPTION 'Runtime unexpectedly stored an appendix with status %', closed;
        EXCEPTION WHEN check_violation THEN
            GET STACKED DIAGNOSTICS violated = CONSTRAINT_NAME;
            IF violated <> 'CK_ContractAppendices_SigningClosed' THEN
                RAISE EXCEPTION 'Unexpected constraint % for status %', violated, closed;
            END IF;
        END;
    END LOOP;
    RAISE NOTICE 'PASS runtime cannot store an appendix past Draft and Cancelled';
END;
$$;

ROLLBACK;
SQL
}

migration_constraints_sql() {
    cat <<'SQL'
\pset pager off
BEGIN;
CREATE FUNCTION pg_temp.expect_rejected(label text, statement text, expected_state text, expected_name text)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
  observed_state text;
  observed_name text;
  observed_column text;
BEGIN
  BEGIN
    EXECUTE statement;
  EXCEPTION WHEN OTHERS THEN
    GET STACKED DIAGNOSTICS observed_state = RETURNED_SQLSTATE, observed_name = CONSTRAINT_NAME,
      observed_column = COLUMN_NAME;
    IF observed_state IS DISTINCT FROM expected_state OR
       COALESCE(NULLIF(observed_name, ''), observed_column) IS DISTINCT FROM expected_name THEN
      RAISE EXCEPTION '%: expected % %, got % % %', label, expected_state, expected_name,
        observed_state, observed_name, observed_column;
    END IF;
    RAISE NOTICE '%: PASS (SQLSTATE %, %)', label, expected_state, expected_name;
    RETURN;
  END;
  RAISE EXCEPTION '%: invalid insert unexpectedly succeeded', label;
END;
$$;

INSERT INTO "AuthUsers" ("Id", "Email", "NormalizedEmail", "DisplayName", "Role", "CreatedAt")
VALUES ('10000000-0000-0000-0000-000000000001', 'c3-admin@example.invalid', 'C3-ADMIN@EXAMPLE.INVALID',
        'Synthetic admin', 'Admin', '2026-12-21 00:00:00+00');

PREPARE grant_row(uuid, uuid, text, text, uuid, timestamptz) AS
INSERT INTO "AdminPermissionGrants" ("Id", "AdminUserId", "Permission", "ScopeType", "ScopeId", "GrantedAt", "RevokedAt")
VALUES ($1, $2, $3, $4, $5, '2026-12-21 00:00:00+00', $6);

EXECUTE grant_row('20000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000001',
                  'support', 'Global', NULL, NULL);
SELECT pg_temp.expect_rejected('grant active unique with NULL scope ID', $$EXECUTE grant_row(
  '20000000-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000001',
  'support', 'Global', NULL, NULL)$$, '23505', 'IX_AdminPermissionGrants_ActiveScope');
SELECT pg_temp.expect_rejected('grant NOT NULL Permission', $$EXECUTE grant_row(
  '20000000-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000001',
  NULL, 'Global', NULL, NULL)$$, '23502', 'Permission');
SELECT pg_temp.expect_rejected('grant check ScopeType/ScopeId', $$EXECUTE grant_row(
  '20000000-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000001',
  'support', 'Global', '30000000-0000-0000-0000-000000000001', NULL)$$, '23514', 'CK_AdminPermissionGrants_Scope');
SELECT pg_temp.expect_rejected('grant check RevokedAt', $$EXECUTE grant_row(
  '20000000-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000001',
  'support', 'Global', NULL, '2026-12-20 00:00:00+00')$$, '23514', 'CK_AdminPermissionGrants_Times');
SELECT pg_temp.expect_rejected('grant foreign key to AuthUsers', $$EXECUTE grant_row(
  '20000000-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000099',
  'support', 'Global', NULL, NULL)$$, '23503', 'FK_AdminPermissionGrants_AuthUsers_AdminUserId');

EXECUTE grant_row('20000000-0000-0000-0000-000000000003', '10000000-0000-0000-0000-000000000001',
                  'support', 'Global', NULL, '2026-12-21 00:01:00+00');

PREPARE outbox_row(uuid, uuid, text, text, text) AS
INSERT INTO "OutboxMessages" ("Id", "RecipientUserId", "Type", "DeduplicationKey", "Payload", "CreatedAt",
                             "NextAttemptAt", "Attempts", "Outcome", "CompletedAt")
VALUES ($1, $2, $3, $4, '{}', '2026-12-21 00:00:00+00', '2026-12-21 00:00:00+00', 0, $5, NULL);
EXECUTE outbox_row('40000000-0000-0000-0000-000000000001', NULL, 'SyntheticJob', 'fixture-1', NULL);
SELECT pg_temp.expect_rejected('outbox unique with NULL recipient', $$EXECUTE outbox_row(
  '40000000-0000-0000-0000-000000000002', NULL, 'SyntheticJob', 'fixture-1', NULL)$$,
  '23505', 'IX_OutboxMessages_Type_RecipientUserId_DeduplicationKey');
SELECT pg_temp.expect_rejected('outbox NOT NULL Type', $$EXECUTE outbox_row(
  '40000000-0000-0000-0000-000000000002', NULL, NULL, 'fixture-2', NULL)$$, '23502', 'Type');
SELECT pg_temp.expect_rejected('outbox check Outcome/CompletedAt', $$EXECUTE outbox_row(
  '40000000-0000-0000-0000-000000000002', NULL, 'SyntheticJob', 'fixture-2', 'Sent')$$,
  '23514', 'CK_OutboxMessages_Outcome');
SELECT pg_temp.expect_rejected('outbox foreign key to AuthUsers', $$EXECUTE outbox_row(
  '40000000-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000099',
  'SyntheticJob', 'fixture-2', NULL)$$, '23503', 'FK_OutboxMessages_AuthUsers_RecipientUserId');

PREPARE notice_row(uuid, text, timestamptz) AS
INSERT INTO "Notifications" ("Id", "RecipientUserId", "Type", "Workspace", "Title", "Body", "CreatedAt", "ReadAt")
VALUES ($1, '10000000-0000-0000-0000-000000000001', 'ContractReady', $2,
        'Fixture notice', 'Fixture body', '2026-12-21 00:00:00+00', $3);

EXECUTE notice_row('60000000-0000-0000-0000-000000000001', 'Tenant', NULL);
SELECT pg_temp.expect_rejected('notification NOT NULL Workspace', $$EXECUTE notice_row(
  '60000000-0000-0000-0000-000000000002', NULL, NULL)$$, '23502', 'Workspace');
SELECT pg_temp.expect_rejected('notification workspace check', $$EXECUTE notice_row(
  '60000000-0000-0000-0000-000000000002', 'Admin', NULL)$$, '23514', 'CK_Notifications_Workspace');
SELECT pg_temp.expect_rejected('notification read time check', $$EXECUTE notice_row(
  '60000000-0000-0000-0000-000000000002', 'Landlord', '2026-12-20 00:00:00+00')$$,
  '23514', 'CK_Notifications_ReadAt');

DO $$
BEGIN
  IF (SELECT count(*) FROM "AdminPermissionGrants") <> 2 OR
     (SELECT count(*) FROM "AdminPermissionGrants" WHERE "RevokedAt" IS NULL) <> 1 OR
     (SELECT count(*) FROM "OutboxMessages") <> 1 THEN
    RAISE EXCEPTION 'Unexpected rows after the rejected writes';
  END IF;
  RAISE NOTICE 'PASS: one active and one revoked grant coexist, one outbox row remains';
END;
$$;
ROLLBACK;
SQL
}
