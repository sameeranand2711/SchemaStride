CREATE TABLE wallet.accounts (
    account_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    owner_user_id bigint NOT NULL REFERENCES identity.users(user_id),
    created_at_utc timestamptz NOT NULL DEFAULT now()
);
