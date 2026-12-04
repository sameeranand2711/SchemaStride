CREATE INDEX CONCURRENTLY ix_ledger_entries_account
    ON wallet.ledger_entries (account_id);
