CREATE TABLE identity.users (
    user_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    external_key text NOT NULL UNIQUE,
    created_at_utc timestamptz NOT NULL DEFAULT now()
);
