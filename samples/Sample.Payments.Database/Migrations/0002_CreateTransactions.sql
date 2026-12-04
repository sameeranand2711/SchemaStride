CREATE TABLE payments.transactions (
    transaction_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    wallet_account_id bigint NOT NULL REFERENCES wallet.accounts(account_id),
    created_at_utc timestamptz NOT NULL DEFAULT now()
);
