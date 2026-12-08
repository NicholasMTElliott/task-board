-- B5: type, priority and estimate become columns; agent sections leave the description.
-- card_type is NULL for untyped cards (no default).
ALTER TABLE board_card
    ADD COLUMN card_type TEXT NULL CHECK (card_type ~ '^[a-z][a-z0-9_-]{0,31}$'),
    ADD COLUMN priority  TEXT NULL CHECK (priority ~ '^P[0-9]$'),
    ADD COLUMN estimate  NUMERIC(8,2) NULL CHECK (estimate >= 0);

CREATE TABLE card_section (
    card_id        BIGINT NOT NULL REFERENCES board_card(card_id) ON DELETE CASCADE,
    section_key    TEXT NOT NULL CHECK (section_key ~ '^(optional:)?[a-z][a-z0-9_-]{0,62}$'),
    content        TEXT NOT NULL CHECK (content <> '' AND length(content) <= 100000),
    content_hash   TEXT NOT NULL,                     -- sha256 hex of UTF-8 content; set by trigger
    position       INT  NOT NULL,                     -- first-write order
    updated_by     TEXT NOT NULL,                     -- agent display name or owner email
    updated_kind   TEXT NOT NULL CHECK (updated_kind IN ('agent','owner')),
    source_step    TEXT NULL,
    source_run_id  TEXT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL DEFAULT now(),
    updated_at_utc TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (card_id, section_key)
);

CREATE FUNCTION card_section_hash() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    NEW.content_hash := encode(sha256(convert_to(NEW.content, 'UTF8')), 'hex');
    RETURN NEW;
END $$;

CREATE TRIGGER card_section_hash BEFORE INSERT OR UPDATE OF content ON card_section
    FOR EACH ROW EXECUTE FUNCTION card_section_hash();

-- Data conversion. Workers are stopped while this runs (as for V35).
DO $conv$
DECLARE
    c        RECORD;
    k        TEXT;
    v        TEXT;
    t        TEXT;
    pr       TEXT;
    est      NUMERIC;
    s        RECORD;
    step     TEXT;
    skey     TEXT;
    pretty   TEXT;
    content  TEXT;
    first_nl INT;
    s_pos    INT;
    e_pos    INT;
    before_t TEXT;
    after_t  TEXT;
    new_body TEXT;
BEGIN
    FOR c IN SELECT card_id, labels, fields, body FROM board_card ORDER BY card_id LOOP
        -- 1. type: first matching label (lower-cased), else a 'type' field, else NULL.
        t := NULL;
        SELECT substr(lower(l), 6) INTO t
          FROM unnest(c.labels) WITH ORDINALITY u(l, o)
         WHERE lower(l) ~ '^type:[a-z][a-z0-9_-]{0,31}$'
         ORDER BY o LIMIT 1;
        IF t IS NULL THEN
            SELECT lower(value) INTO t FROM jsonb_each_text(c.fields)
             WHERE lower(key) = 'type' AND lower(value) ~ '^[a-z][a-z0-9_-]{0,31}$'
             ORDER BY key LIMIT 1;
        END IF;
        FOR k IN SELECT l FROM unnest(c.labels) l WHERE lower(l) LIKE 'type:%' AND lower(l) !~ '^type:[a-z][a-z0-9_-]{0,31}$' LOOP
            RAISE NOTICE 'card %: dropped invalid type label %', c.card_id, k;
        END LOOP;

        -- 2. priority / estimate from fields (any key case); invalid values are dropped with a notice.
        pr := NULL; est := NULL;
        FOR k, v IN SELECT key, value FROM jsonb_each_text(c.fields) ORDER BY key LOOP
            IF lower(k) = 'priority' THEN
                IF upper(v) ~ '^P[0-9]$' THEN pr := COALESCE(pr, upper(v));
                ELSE RAISE NOTICE 'card %: dropped invalid priority %', c.card_id, v; END IF;
            ELSIF lower(k) = 'estimate' THEN
                IF v ~ '^[0-9]+(\.[0-9]+)?$' AND length(split_part(v, '.', 1)) <= 6 AND round(v::numeric, 2) <= 999999.99 THEN
                    est := COALESCE(est, round(v::numeric, 2));
                ELSE RAISE NOTICE 'card %: dropped invalid or out-of-range estimate %', c.card_id, v; END IF;
            ELSIF lower(k) = 'type' AND t IS NOT NULL AND lower(v) <> t THEN
                RAISE NOTICE 'card %: type field % differs from label type %; field dropped', c.card_id, v, t;
            ELSIF lower(k) = 'type' AND t IS NULL THEN
                RAISE NOTICE 'card %: dropped invalid type field %', c.card_id, v;
            END IF;
        END LOOP;

        new_body := c.body;
        s_pos := position('<!-- aiboard:managed-section-start -->' IN c.body);

        UPDATE board_card SET
            card_type = t,
            priority  = pr,
            estimate  = est,
            labels    = ARRAY(SELECT l FROM unnest(c.labels) WITH ORDINALITY u(l, o) WHERE lower(l) NOT LIKE 'type:%' ORDER BY o),
            fields    = COALESCE((SELECT jsonb_object_agg(key, value) FROM jsonb_each(c.fields)
                                   WHERE lower(key) NOT IN ('type', 'priority', 'estimate')), '{}'::jsonb)
         WHERE card_id = c.card_id;

        -- 3. Sections from the managed block.
        IF s_pos > 0 THEN
            FOR s IN
                SELECT m.g[1] AS step_name, m.g[2] AS raw, m.ord
                  FROM regexp_matches(c.body, '<!-- step-section:([^ >]+?) -->\n(.*?)\n?<!-- /step-section:\1 -->', 'g')
                       WITH ORDINALITY AS m(g, ord)
                 ORDER BY m.ord
            LOOP
                step := s.step_name;
                skey := CASE step WHEN 'create_design' THEN 'design' ELSE step END;
                pretty := initcap(regexp_replace(regexp_replace(step, '^optional:', ''), '[_:-]+', ' ', 'g'));
                content := s.raw;
                content := regexp_replace(content, '^<!-- (open-questions|resolved-decisions)-(start|end) -->[ \t]*(\n|$)', '', 'ng');
                first_nl := position(E'\n' IN content);
                IF first_nl > 0 AND substr(content, 1, first_nl - 1) = '## ' || pretty THEN
                    content := substr(content, first_nl + 1);
                ELSIF first_nl = 0 AND content = '## ' || pretty THEN
                    content := '';
                END IF;
                content := btrim(content, E' \t\r\n');
                IF content = '' OR content = '_No durable section update from this step._' THEN
                    CONTINUE;
                END IF;
                IF skey !~ '^(optional:)?[a-z][a-z0-9_-]{0,62}$' THEN
                    RAISE NOTICE 'card %: section key % is invalid; section dropped', c.card_id, skey;
                    CONTINUE;
                END IF;
                IF length(content) > 100000 THEN content := left(content, 100000); END IF;
                INSERT INTO card_section (card_id, section_key, content, content_hash, position, updated_by, updated_kind, source_step)
                VALUES (c.card_id, skey, content, '', (s.ord - 1)::int, 'migration', 'agent', step)
                ON CONFLICT (card_id, section_key) DO NOTHING;
                RAISE NOTICE 'card %: section % (% chars)', c.card_id, skey, length(content);
            END LOOP;

            -- 4. Body = everything outside the managed block.
            before_t := substr(c.body, 1, s_pos - 1);
            e_pos := position('<!-- aiboard:managed-section-end -->' IN c.body);
            after_t := CASE WHEN e_pos > 0 THEN substr(c.body, e_pos + length('<!-- aiboard:managed-section-end -->')) ELSE '' END;
            new_body := regexp_replace(before_t, '\s+$', '');
            IF btrim(after_t, E' \t\r\n') <> '' THEN
                new_body := new_body || E'\n\n' || btrim(after_t, E' \t\r\n');
            END IF;
            UPDATE board_card SET body = new_body WHERE card_id = c.card_id;
        END IF;
    END LOOP;
END
$conv$;
