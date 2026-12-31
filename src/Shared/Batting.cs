using UnityEngine;

namespace PuckBaseball
{
    // Where a batter stands, the bat in their hands and what it does to a ball. The server plays with this
    // and clients draw it, so the bat you see is the bat that hits. The idea of working the contact out
    // instead of leaving it to the hockey stick is from PuckSlapball by lanedav51
    // (github.com/lanedav51/PuckSlapball), with their permission.
    //
    // Directions are those of the strike zone (StrikeZoneShape): z towards the mound, and x to the right of
    // a batter who looks at the pitcher. Numbers are for a right-hander; a left-hander is the mirror image.
    public static class Batting
    {
        // ---- the stance ----

        // Beside the plate, turned half-way towards it. The hands are then level with the plate, so the
        // bat is at full speed and square to the pitch when it gets there.
        private static readonly Vector2 StandsAt = new Vector2(-1.21f, -0.97f);
        private const float TURNED = 45f;       // degrees from the pitcher to the plate
        private const float LOOKS = 20f;        // the same for the eyes: the pitcher and the zone are both in view
        private const float LOOKS_DOWN = 9f;
        // How far they can step, across and along. As far as the chalk of the box goes: away from the plate a pitch
        // on the inside edge of the zone meets the good part of the bat, and next to it one on the outside edge does.
        public static readonly Vector2 Steps = new Vector2(0.5f, 0.35f);

        private static float Side(PlayerHandedness hand) => hand == PlayerHandedness.Left ? -1f : 1f;

        public static Vector3 Spot(PlayerHandedness hand, Vector2 step = default) =>
            OnGround(StandsAt.x * Side(hand) + step.x, StandsAt.y + step.y);

        // Everywhere a batter can have stepped to, and a little more
        private const float BESIDE = 0.25f;

        public static bool IsInBox(Vector3 at, PlayerHandedness hand)
        {
            Vector3 off = StrikeZoneShape.ToLocal(at) - StrikeZoneShape.ToLocal(Spot(hand));
            return Mathf.Abs(off.x) <= Steps.x + BESIDE && Mathf.Abs(off.z) <= Steps.y + BESIDE;
        }

        public static Quaternion Facing(PlayerHandedness hand) =>
            StrikeZoneShape.Rotation * Quaternion.Euler(0f, TURNED * Side(hand), 0f);

        // Down, and to the side of where the body faces
        public static Vector2 Look(PlayerHandedness hand) => new Vector2(LOOKS_DOWN, (LOOKS - TURNED) * Side(hand));

        // The stick's aim with the bat held back, ready to swing
        public static Vector2 Ready(PlayerHandedness hand) => new Vector2(12f, 92f * Side(hand));

        private static Vector3 OnGround(float across, float along)
        {
            Vector3 at = StrikeZoneShape.Center + StrikeZoneShape.Rotation * new Vector3(across, 0f, along);
            return new Vector3(at.x, 0f, at.z);
        }

        // ---- the batter's room ----

        // Until the ball is hit nobody else gets this close to the plate. The batter has to see the pitch, and
        // nobody's stick may get anywhere near the bat.
        public const float RoomRadius = 9f;     // to the middle of the other player
        public const float BodyRadius = 0.4f;
        public static Vector3 RoomCentre => OnGround(0f, 0f);

        // Only the catcher has a place in there, behind the plate and this far to each side of it. A stick
        // reaches 2.7 m, and from here that is not even level with the batter's back.
        public const float CatcherBehind = 4.6f, CatcherAside = 2.5f;
        public static Vector3 CatcherSpot(float aside, float further) => OnGround(aside, -CatcherBehind - further);

        // ---- the bat ----

        public const float Length = 1.73f;      // as big next to our ball as a real bat is next to a real one
        private const float KNOB = 0.03f;       // from the hands
        private const float THICK_KNOB = 0.05f, THICK_END = 0.135f; // radius
        private const float CLOSER = 0.07f, FURTHER = 0.1f; // one click of the wheel
        public const float ChokeSpeed = 1f;     // m/s

        public readonly struct Bat
        {
            public readonly Vector3 Knob, End;

            public Bat(Vector3 knob, Vector3 end)
            {
                Knob = knob;
                End = end;
            }

            // 0 is the knob, 1 the end
            public Vector3 At(float along) => Vector3.LerpUnclamped(Knob, End, along);

            public static Bat Lerp(in Bat a, in Bat b, float t) =>
                new Bat(Vector3.LerpUnclamped(a.Knob, b.Knob, t), Vector3.LerpUnclamped(a.End, b.End, t));
        }

        // How much further out than usual the bat is held. The wheel's clicks are those of the game's blade
        // angle, which every client knows of every player. A server from before LongReach (PitchProtocol) moves
        // the bat out no further than in.
        public static float Choke(int clicks, bool longReach = true)
        {
            clicks = Mathf.Clamp(clicks, -4, 4);
            return clicks * (clicks > 0 && longReach ? FURTHER : CLOSER);
        }

        // The bat points where the stick does.
        public static Bat Hold(Vector3 hands, Vector3 blade, float choke)
        {
            Vector3 way = (blade - hands).normalized;
            float end = KNOB + Length + choke;
            if (way.y < 0f) end = Mathf.Min(end, (hands.y - THICK_END) / -way.y); // not into the ground
            return new Bat(hands + way * (end - Length), hands + way * end);
        }

        // ---- bat on ball ----

        public struct Contact
        {
            public float When;      // in this step, 0 to 1
            public float Along;     // the bat, 0 to 1
            public float Under;     // metres the bat was below the middle of the ball
            public float Angle;     // degrees the bat was ahead of square: early, or late if negative
            public float Speed;     // m/s of the bat there, forwards
            public float Turn;      // rad/s of the whole bat
            public Vector3 Ball;    // where the ball was
        }

        private const float SWINGS = 4f;        // m/s; a slower bat lets the ball past, unless they bunt
        private const float HELD_BACK = -25f;   // degrees; nobody bunts with a bat further back than that
        private const float BACKWARDS = -1.5f;  // m/s; or with one on its way back
        private const float LAST_CHANCE = -1.55f; // metres; behind that the ball is past the batter
        // Timing is the game. Height makes the hit, but a full swing may be this far off and still get it.
        private const float HEIGHT_HELP = 0.36f;

        // Nobody can hit it any more.
        public static bool IsPast(Vector3 ball) => StrikeZoneShape.ToLocal(ball).z < LAST_CHANCE;

        // The first moment of a step at which the bat touches the ball. Both are walked together, so neither
        // can skip past the other. A bat that isn't swung only stops the ball if its owner wants to bunt.
        public static bool Meet(in Bat before, in Bat now, Vector3 ballBefore, Vector3 ballNow, float seconds, bool bunting, out Contact contact)
        {
            contact = default;
            Bat a = Local(before), b = Local(now);
            Vector3 from = StrikeZoneShape.ToLocal(ballBefore), to = StrikeZoneShape.ToLocal(ballNow);
            float travel = (b.End - a.End).magnitude + (to - from).magnitude;
            int slices = Mathf.Clamp(Mathf.CeilToInt(travel / 0.02f), 2, 64);
            float turn = Vector3.Angle(a.End - a.Knob, b.End - b.Knob) * Mathf.Deg2Rad / seconds;
            for (int i = 0; i <= slices; i++)
            {
                float t = i / (float)slices;
                Bat bat = Bat.Lerp(a, b, t);
                Vector3 ball = Vector3.LerpUnclamped(from, to, t);
                if (ball.z < LAST_CHANCE) return false;

                Vector3 line = bat.End - bat.Knob;
                float along = Mathf.Clamp01(Vector3.Dot(ball - bat.Knob, line) / line.sqrMagnitude);
                float speed = Vector3.Dot(b.At(along) - a.At(along), Front(line)) / seconds;
                float angle = Angle(line);
                if (speed < SWINGS && (!bunting || speed < BACKWARDS || angle < HELD_BACK)) continue;

                Vector3 off = ball - bat.At(along);
                float under = off.y;
                off.y = Mathf.Sign(under) * Mathf.Max(0f, Mathf.Abs(under) - HEIGHT_HELP * Mathf.InverseLerp(SWINGS, 10f, speed));
                float reach = BallRadius + Mathf.Lerp(THICK_KNOB, THICK_END, along);
                if (off.sqrMagnitude > reach * reach) continue;

                contact = new Contact { When = t, Along = along, Under = under, Angle = angle, Speed = speed, Turn = turn, Ball = Vector3.LerpUnclamped(ballBefore, ballNow, t) };
                return true;
            }
            return false;
        }

        public const float BallRadius = 0.15f;  // as wide as the puck

        // The best place to hit it, and how far off costs a good third of the power
        private const float SWEET = 0.8f, SWEET_WIDTH = 0.15f;  // along the bat
        private const float UNDER = 0.08f, UNDER_WIDTH = 0.22f; // metres
        private const float LIVELY = 3.5f;      // times the bat's speed
        private const float PITCH_BACK = 0.2f;  // times the pitch's
        private const float HARDEST = 60f;      // m/s. The air is thick: it takes 50 to get over the fence at the lines, 100 m away
        private const float SPRAY = 1.3f;       // times the bat's angle

        private static float Good(float off, float width) => 0.4f + 0.6f * Mathf.Exp(-off * off / (width * width));

        // How the ball comes off the bat. There are no dice: early pulls it and late pushes it the other way,
        // under the ball lifts it and over it drives it into the ground.
        public static Vector3 Off(in Contact contact, Vector3 pitch, PlayerHandedness hand)
        {
            float full = Mathf.InverseLerp(SWINGS * 0.75f, 8f, contact.Speed);

            // A swing. A bat held further out reaches further, but doesn't hit harder.
            float power = contact.Turn * contact.Along * Length * Good(contact.Along - SWEET, SWEET_WIDTH) * Good(contact.Under - UNDER, UNDER_WIDTH);
            float speed = Mathf.Min(HARDEST, PITCH_BACK * pitch.magnitude + LIVELY * power);
            float loft = 12f + 60f * (float)System.Math.Tanh(contact.Under / 0.5f);

            // A bat that is only held out: a bunt
            float bunt = 0.22f * pitch.magnitude + 1.2f * Mathf.Max(0f, contact.Speed);
            float up = 40f * Mathf.Clamp(contact.Under / (BallRadius + THICK_END), -1f, 1f);

            float bearing = -contact.Angle * Side(hand) * Mathf.Lerp(1f, SPRAY, full) * Mathf.Deg2Rad;
            loft = Mathf.Lerp(up, loft, full) * Mathf.Deg2Rad;
            speed = Mathf.Lerp(bunt, speed, full);
            var way = new Vector3(Mathf.Sin(bearing) * Mathf.Cos(loft), Mathf.Sin(loft), Mathf.Cos(bearing) * Mathf.Cos(loft));
            return StrikeZoneShape.Rotation * way * speed;
        }

        // Degrees ahead of square, for a bat somewhere in the world
        public static float Angle(in Bat bat) => Angle(Local(bat).End - Local(bat).Knob);

        // The bat comes from the batter's side of the plate, whichever that is.
        private static float Angle(Vector3 line) => Mathf.Atan2(line.z, Mathf.Abs(line.x)) * Mathf.Rad2Deg;

        // The side of the bat that faces the field
        private static Vector3 Front(Vector3 line)
        {
            var front = new Vector3(-line.z, 0f, line.x).normalized;
            return line.x < 0f ? -front : front;
        }

        private static Bat Local(in Bat bat) => new Bat(StrikeZoneShape.ToLocal(bat.Knob), StrikeZoneShape.ToLocal(bat.End));
    }
}
