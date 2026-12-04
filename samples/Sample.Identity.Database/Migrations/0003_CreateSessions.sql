CREATE TABLE identity.sessions (
    session_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    user_id bigint NOT NULL REFERENCES identity.users(user_id),
    created_at_utc timestamptz NOT NULL DEFAULT now()
);
