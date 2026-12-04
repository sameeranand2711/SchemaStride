CREATE TABLE wallet.ledger_entries (
    entry_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    account_id bigint NOT NULL REFERENCES wallet.accounts(account_id),
    recorded_at_utc timestamptz NOT NULL DEFAULT now()
);
